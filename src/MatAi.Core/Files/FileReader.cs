using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using MatAi.Core.Entities;

namespace MatAi.Core.Files;

/// <summary>
/// Reads the text of a file in a process of its own: MatAi's program once more (<c>MatAi.Web.dll --read-file …</c>) with a cap on its memory and nothing of MatAi's
/// environment. A small file from outside can unpack to gigabytes inside a parser, nest so deep that the stack ends or never come to an end; that costs this process,
/// never the site. Plain text needs no parser and is read by <see cref="FileText"/> itself.
/// </summary>
public static class FileReader
{
    public const string Command = "--read-file";

    public const string TooMuch = "Reading its text takes too much memory.";
    public const string TooLong = "Reading its text took too long.";
    public const string NotStarted = "MatAi could not start its reader for this file.";

    /// <summary>What the parsers may take. Two readers run at a time.</summary>
    private const long MaxMemory = 400L * 1024 * 1024;

    // ------------------------------------------------------------------ the site's side

    /// <summary>The text of the file at <paramref name="path"/>; every end of the process that is not an answer is a note.</summary>
    public static async Task<ExtractedText> ReadAsync(string path, FileType type, TextLimits limits, CancellationToken ct)
    {
        using var process = new Process { StartInfo = StartInfo(path, type, limits) };
        try
        {
            if (!process.Start())
            {
                return new ExtractedText(null, NotStarted);
            }
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
        {
            return new ExtractedText(null, NotStarted);
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(limits.Timeout);
        try
        {
            // What a parser that dies writes about itself is read and dropped, else the full pipe would hold it.
            var errors = process.StandardError.BaseStream.CopyToAsync(Stream.Null, timeout.Token);
            var answer = await ReadAnswerAsync(process.StandardOutput.BaseStream, limits, timeout.Token);
            await errors;
            await process.WaitForExitAsync(timeout.Token);
            return process.ExitCode == 0 && answer is not null ? answer : new ExtractedText(null, TooMuch);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new ExtractedText(null, TooLong);
        }
        finally
        {
            Stop(process);
        }
    }

    private static ProcessStartInfo StartInfo(string path, FileType type, TextLimits limits)
    {
        var start = new ProcessStartInfo(Host()) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        foreach (var argument in new[]
                 {
                     Path.Combine(AppContext.BaseDirectory, "MatAi.Web.dll"), Command, Path.GetFullPath(path), type.Kind.ToString(), type.MediaType, type.Extension,
                     Number(limits.MaxChars), Number(limits.MaxEntries), Number(limits.MaxUnpacked), Number(limits.MaxPages), Number((long)limits.Timeout.TotalMilliseconds),
                 })
        {
            start.ArgumentList.Add(argument);
        }

        // Keys and passwords of the environment are none of its business: only what the runtime needs.
        var kept = start.Environment.Where(v => v.Key.ToUpperInvariant() is "PATH" or "SYSTEMROOT" or "TEMP" or "TMP" or "TMPDIR" or "HOME" or "USERPROFILE" or "LD_LIBRARY_PATH" or "DOTNET_ROOT"
            or "DOTNET_SYSTEM_GLOBALIZATION_INVARIANT" or "MALLOC_ARENA_MAX").ToList();
        start.Environment.Clear();
        foreach (var (name, value) in kept)
        {
            start.Environment[name] = value;
        }

        start.Environment["DOTNET_GCHeapHardLimit"] = MaxMemory.ToString("X", CultureInfo.InvariantCulture);
        start.Environment["DOTNET_gcServer"] = "0";
        start.Environment["DOTNET_gcConcurrent"] = "0";
        start.Environment["DOTNET_EnableDiagnostics"] = "0";
        start.Environment["DOTNET_DbgEnableMiniDump"] = "0";
        return start;

        static string Number(long value) => value.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>The <c>dotnet</c> that runs MatAi (it lies three folders above the runtime), also when MatAi was started by its own exe.</summary>
    private static string Host()
        => Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", "..", OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet"));

    /// <summary>The answer of <see cref="Write"/>; null when it broke off or is longer than it may be.</summary>
    private static async Task<ExtractedText?> ReadAnswerAsync(Stream output, TextLimits limits, CancellationToken ct)
    {
        var bytes = new MemoryStream();
        var buffer = new byte[81920];
        int read;
        while ((read = await output.ReadAsync(buffer, ct)) > 0)
        {
            if (bytes.Length + read > (limits.MaxChars * 2L) + 10_000)
            {
                return null;
            }

            bytes.Write(buffer, 0, read);
        }

        try
        {
            bytes.Position = 0;
            using var reader = new BinaryReader(bytes);
            var (hasText, note, pictures) = (reader.ReadBoolean(), reader.ReadString(), reader.ReadInt32());
            var length = reader.ReadInt32();
            var text = reader.ReadBytes(length);
            return text.Length == length ? new ExtractedText(hasText ? Encoding.Unicode.GetString(text) : null, note.Length > 0 ? note : null, pictures) : null;
        }
        catch (Exception ex) when (ex is IOException or FormatException or ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    private static void Stop(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill();
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // It ended by itself in between.
        }
    }

    // ------------------------------------------------------------------ the reader's side

    /// <summary>The whole program of the reader: the file named in the arguments of <see cref="StartInfo"/>, its text to the standard output, 0 when it answered.</summary>
    public static int Run(string[] args)
    {
        if (args.Length != 10 || args[0] != Command)
        {
            return 2;
        }

        long N(int i) => long.Parse(args[i], CultureInfo.InvariantCulture);
        var limits = new TextLimits { MaxChars = (int)N(5), MaxEntries = (int)N(6), MaxUnpacked = N(7), MaxPages = (int)N(8), Timeout = TimeSpan.FromMilliseconds(N(9)) };
        // When MatAi is gone, nobody stops a reader that hangs.
        using var end = new Timer(_ => Environment.Exit(3), null, limits.Timeout + TimeSpan.FromSeconds(5), Timeout.InfiniteTimeSpan);
        using var file = new FileStream(args[1], FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        var text = FileText.Extract(file, new FileType(Enum.Parse<ChatFileKind>(args[2]), args[3], args[4]), limits);
        using var output = Console.OpenStandardOutput();
        Write(output, text);
        return 0;
    }

    private static void Write(Stream output, ExtractedText text)
    {
        var bytes = Encoding.Unicode.GetBytes(text.Text ?? string.Empty);
        using var writer = new BinaryWriter(output);
        writer.Write(text.Text is not null);
        writer.Write(text.Note ?? string.Empty);
        writer.Write(text.PicturePages);
        writer.Write(bytes.Length);
        writer.Write(bytes);
    }
}
