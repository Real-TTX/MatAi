using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using MatAi.Core.Connectors;
using MatAi.Core.Entities;
using MatAi.Core.Files;

namespace MatAi.Core.Agents;

/// <summary>
/// The built-in tools for the files of the conversation (<see cref="Agent.Files"/>): list them, read the text of one, look at a picture, make a text file. They need
/// no credential and reach only the files of the conversation they run in; <see cref="ToolRules.File"/> decides about them.
/// </summary>
public static class FileTools
{
    public const string List = "file_list";
    public const string Read = "file_read";
    public const string View = "file_view";
    public const string Create = "file_create";

    /// <summary>The largest file an agent makes, in bytes.</summary>
    public const int MaxCreateBytes = 1024 * 1024;

    public static bool IsFileTool(string tool) => tool is List or Read or View or Create;

    /// <summary>The functions for the model; looking at a picture only for a model that sees.</summary>
    public static IEnumerable<ToolOffer> Offer(bool vision)
    {
        yield return Of(List, "List the files of this conversation (attached by the person, brought by a tool or made by you): id, name, type, size.", []);
        yield return Of(Read, "Read the text of a file of this conversation: a PDF, an office document, a mail, a text file. A long one comes in pieces: read on with offset.",
            new JsonObject
            {
                ["id"] = ConnectorTools.Integer("The id of the file."),
                ["offset"] = ConnectorTools.Integer("The character to start at (0 is the start)."),
                ["limit"] = ConnectorTools.Integer("The most characters to read."),
            }, "id");
        if (vision)
        {
            yield return Of(View, "Look at a picture of this conversation, or at a PDF that is a scan without text.",
                new JsonObject { ["id"] = ConnectorTools.Integer("The id of the file.") }, "id");
        }

        yield return Of(Create, "Make a new text file for the person to download: md, txt, csv, json, html, xml, svg, yaml or source code. It never replaces a file; give the whole content.",
            new JsonObject
            {
                ["name"] = ConnectorTools.String("The name with its extension: report.md, contacts.csv."),
                ["content"] = ConnectorTools.String("The whole content of the file."),
            }, "name", "content");
    }

    /// <summary>What the log shows of a call: the file's id, or the name of the one it makes.</summary>
    public static string InputOf(string tool, JsonObject args) => tool switch
    {
        List => string.Empty,
        Create => FileTypes.CleanName(ConnectorTools.Text(args, "name")),
        Read when ConnectorTools.Int(args, "offset") is > 0 and var offset => $"file {ConnectorTools.Text(args, "id")} from {offset}",
        _ => "file " + ConnectorTools.Text(args, "id"),
    };

    /// <summary>Runs a call that the rules let run.</summary>
    /// <param name="limit">The most characters the agent keeps of an output: a piece of a text fits into it with its head line.</param>
    public static async Task<ToolOutcome> RunAsync(string tool, JsonObject args, IToolFiles files, int limit, CancellationToken ct)
    {
        if (tool == List)
        {
            var all = await files.ListAsync(ct);
            return Done(all.Count == 0 ? "This conversation has no files." : string.Join('\n', all.Select(Line)));
        }

        if (tool == Create)
        {
            var bytes = Encoding.UTF8.GetBytes(ConnectorTools.Text(args, "content"));
            var (made, error) = await files.SaveAsync(ConnectorTools.Text(args, "name"), bytes, ChatFileSource.Agent, ct: ct);
            return made is null
                ? ToolOutcome.Failed(error ?? "The file could not be made.")
                : Done($"Made {Line(made)}. The person sees it below this call and can download it.", made);
        }

        var id = ConnectorTools.Int(args, "id");
        var file = id is { } known ? await files.GetAsync(known, ct) : null;
        if (file is null)
        {
            return ToolOutcome.Failed($"This conversation has no file {ConnectorTools.Text(args, "id")}. file_list names them.");
        }

        if (tool == View)
        {
            return file.Kind == ChatFileKind.Image || file.IsScan
                ? Done($"{Line(file)}. You see it below.", file)
                : ToolOutcome.Failed($"\"{file.Name}\" is no picture. Read it with file_read.");
        }

        if (file.Kind == ChatFileKind.Image || file.IsScan)
        {
            return ToolOutcome.Failed($"\"{file.Name}\" is {(file.IsScan ? "a scan without text" : "a picture")}. Look at it with file_view, if you have it.");
        }

        var room = Math.Max(500, limit - 400);
        var part = await files.TextAsync(file, ConnectorTools.Int(args, "offset") ?? 0, Math.Clamp(ConnectorTools.Int(args, "limit") ?? room, 1, room), ct);
        if (part is null)
        {
            return ToolOutcome.Failed($"\"{file.Name}\" cannot be read as text. {file.TextNote}".Trim());
        }

        var head = $"\"{file.Name}\" (file {file.Id}), characters {part.Offset} to {part.Offset + part.Text.Length} of {part.Total}."
                   + (part.Next is { } next ? $" Read on with offset {next}." : string.Empty)
                   + (file.TextNote is { } note ? " " + note : string.Empty);
        return Done(head + "\n\n" + part.Text);
    }

    /// <summary>A file in one line for the model: its id, name, type, size and what it holds.</summary>
    public static string Line(ChatFile file)
    {
        var about = file.Kind == ChatFileKind.Image ? $", {file.Width}x{file.Height} pixels"
            : file.IsScan ? ", a scan without text"
            : file.TextLength is { } length ? $", {length.ToString("N0", CultureInfo.InvariantCulture)} characters"
            : ", not readable";
        return $"file {file.Id}: \"{file.Name}\" ({file.MediaType}, {ChatFileService.Size(file.Size)}{about})";
    }

    private static ToolOutcome Done(string output, ChatFile? file = null) => new(ToolRunStatus.Done, output) { Files = file is null ? [] : [file.Id] };

    private static ToolOffer Of(string name, string description, JsonObject properties, params string[] required)
        => new(name, name, ConnectorTools.Function(name, description, properties, required));
}
