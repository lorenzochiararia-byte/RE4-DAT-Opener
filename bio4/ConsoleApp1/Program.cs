using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;

namespace Bio4Dat;

internal readonly record struct Entry(int Off, int Size);

internal static class Program
{
    // Assinaturas conhecidas (usadas para detectar extensão e para carving)
    private static readonly (string Ext, byte[] Magic)[] Sigs =
    {
        (".tpl",  new byte[] { 0x00, 0x20, 0xAF, 0x30 }),
        (".dds",  "DDS "u8.ToArray()),
        (".riff", "RIFF"u8.ToArray()),
        (".ogg",  "OggS"u8.ToArray()),
        (".png",  new byte[] { 0x89, (byte)'P', (byte)'N', (byte)'G' }),
        (".zip",  new byte[] { (byte)'P', (byte)'K', 0x03, 0x04 }),
        (".sar",  new byte[] { (byte)'S', (byte)'A', (byte)'R', 0x00 }),
    };

    // ---------- utilidades ----------

    private static bool MatchAt(ReadOnlySpan<byte> d, int p, byte[] m) =>
        p >= 0 && p + m.Length <= d.Length && d.Slice(p, m.Length).SequenceEqual(m);

    private static string GuessExt(byte[] d, int off, int size)
    {
        var slice = d.AsSpan(off, Math.Min(size, 16));
        foreach (var (ext, magic) in Sigs)
            if (MatchAt(slice, 0, magic)) return ext;
        return ".bin";
    }

    private static uint Rd32(byte[] d, int p, bool be) =>
        be ? BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(p, 4))
           : BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(p, 4));

    // ---------- estratégias de extração ----------

    // Estratégia 1/2: uint32 count + count * uint32 offsets (LE ou BE)
    private static bool TryOffsetTable(byte[] d, bool be, out List<Entry> result)
    {
        result = new List<Entry>();
        if (d.Length < 8) return false;

        uint count = Rd32(d, 0, be);
        if (count == 0 || count > 200_000) return false;

        long tableEnd = 4L + (long)count * 4;
        if (tableEnd > d.Length) return false;

        var offs = new uint[count];
        for (int i = 0; i < count; i++)
        {
            offs[i] = Rd32(d, 4 + i * 4, be);
            if (offs[i] < tableEnd || offs[i] > d.Length) return false;
            if (i > 0 && offs[i] < offs[i - 1]) return false;
        }

        for (int i = 0; i < count; i++)
        {
            long end = (i + 1 < count) ? offs[i + 1] : d.Length;
            if (end > offs[i])
                result.Add(new Entry((int)offs[i], (int)(end - offs[i])));
        }
        return result.Count > 0;
    }

    // Estratégia 3: carving por assinatura
    private static bool TryCarve(byte[] d, out List<Entry> result)
    {
        result = new List<Entry>();
        var pos = new List<int>();

        for (int i = 0; i + 4 <= d.Length; i++)
        {
            foreach (var (_, magic) in Sigs)
            {
                if (d[i] == magic[0] && MatchAt(d, i, magic))
                {
                    pos.Add(i);
                    break;
                }
            }
        }
        if (pos.Count < 2) return false;

        for (int i = 0; i < pos.Count; i++)
        {
            int end = (i + 1 < pos.Count) ? pos[i + 1] : d.Length;
            result.Add(new Entry(pos[i], end - pos[i]));
        }
        return true;
    }

    // ---------- extração ----------

    private static int Extract(byte[] d, string outDir, int depth, bool carve)
    {
        List<Entry> es;
        string mode;

        if (TryOffsetTable(d, false, out es)) mode = "tabela LE";
        else if (TryOffsetTable(d, true, out es)) mode = "tabela BE";
        else if (carve && TryCarve(d, out es)) mode = "carving";
        else return 0;

        Console.WriteLine($"{new string(' ', depth * 2)}  modo: {mode} ({es.Count} entradas)");
        return WriteEntries(d, es, outDir, depth);
    }

    private static int WriteEntries(byte[] d, List<Entry> es, string outDir, int depth)
    {
        Directory.CreateDirectory(outDir);
        int n = 0;

        for (int i = 0; i < es.Count; i++)
        {
            var e = es[i];
            string ext = GuessExt(d, e.Off, e.Size);
            string outFile = Path.Combine(outDir, $"{i:D4}{ext}");

            byte[] sub = d.AsSpan(e.Off, e.Size).ToArray();
            File.WriteAllBytes(outFile, sub);
            n++;

            // Aninhado: se o arquivo extraído também for um container, extrai de novo
            if (depth < 3 && ext == ".bin")
            {
                if (TryOffsetTable(sub, false, out _) || TryOffsetTable(sub, true, out _))
                    Extract(sub, Path.Combine(outDir, $"{i:D4}_ext"), depth + 1, false);
            }
        }
        return n;
    }

    private static void ProcessFile(string input, string outDir)
    {
        Console.WriteLine($"[+] {input}");

        byte[] d;
        try { d = File.ReadAllBytes(input); }
        catch (Exception ex)
        {
            Console.WriteLine($"  erro ao ler: {ex.Message}");
            return;
        }

        int n = Extract(d, outDir, 0, true);
        if (n == 0)
            Console.WriteLine("  formato nao reconhecido (envie o header para ajustar)");
        else
            Console.WriteLine($"  {n} arquivos extraidos -> {outDir}");
    }

    // ---------- entrada do programa ----------

    private static int Run(string[] args)
    {
        string? input;
        string? outArg = args.Length > 1 ? args[1] : null;

        if (args.Length >= 1)
        {
            input = args[0];
        }
        else
        {
            Console.WriteLine("Bio4Dat - extrator de .DAT");
            Console.Write("Arraste o .dat (ou uma pasta) para esta janela e aperte Enter: ");
            input = Console.ReadLine();
        }

        input = input?.Trim().Trim('"');
        if (string.IsNullOrWhiteSpace(input))
        {
            Console.WriteLine("Nenhum caminho informado.");
            return 1;
        }

        if (Directory.Exists(input))
        {
            string outRoot = Path.GetFullPath(outArg ?? Path.Combine(input, "_extraido"));
            int found = 0;

            foreach (var file in Directory.EnumerateFiles(input, "*.*", SearchOption.AllDirectories))
            {
                if (!file.EndsWith(".dat", StringComparison.OrdinalIgnoreCase)) continue;
                if (Path.GetFullPath(file).StartsWith(outRoot, StringComparison.OrdinalIgnoreCase)) continue;

                found++;
                string rel = Path.ChangeExtension(Path.GetRelativePath(input, file), null);
                ProcessFile(file, Path.Combine(outRoot, rel));
            }

            if (found == 0) Console.WriteLine("Nenhum arquivo .dat encontrado na pasta.");
            return 0;
        }

        if (File.Exists(input))
        {
            string outDir = outArg ?? Path.Combine(
                Path.GetDirectoryName(Path.GetFullPath(input))!,
                Path.GetFileNameWithoutExtension(input) + "_ext");
            ProcessFile(input, outDir);
            return 0;
        }

        Console.WriteLine($"Arquivo ou pasta nao encontrado: {input}");
        return 1;
    }

    private static int Main(string[] args)
    {
        int code;
        try
        {
            code = Run(args);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"\nERRO: {ex}");
            code = 2;
        }

        Console.WriteLine("\nPressione qualquer tecla para sair...");
        Console.ReadKey();
        return code;
    }
}