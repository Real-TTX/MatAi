using System.Text.Json.Nodes;
using MatAi.Core.Agents;
using MatAi.Core.Entities;

namespace MatAi.Web.Support;

/// <summary>How a tool call looks on the pages: the colour of its state (the words say it too, COLOR-04) and its icon.</summary>
public static class RunView
{
    public static string Tone(ToolRun run) => Tone(run.Status, run.Tool, run.ExitCode);

    public static string Tone(ToolRunStatus status, string tool, int? exitCode) => status switch
    {
        ToolRunStatus.Done when tool == AgentRunner.SshExec && exitCode is { } code && code != 0 => "mat-pill--warn",
        ToolRunStatus.Done when tool is AgentRunner.HttpRequest or "web_fetch" or "browser_open" && exitCode is >= 400 => "mat-pill--warn",
        ToolRunStatus.Done => "mat-pill--ok",
        ToolRunStatus.Failed or ToolRunStatus.TimedOut => "mat-pill--error",
        ToolRunStatus.Denied or ToolRunStatus.Refused => "mat-pill--warn",
        ToolRunStatus.Waiting => "mat-pill--info",
        ToolRunStatus.Running => "mat-pill--busy",
        _ => "mat-pill--plain",
    };

    public static string Icon(string tool) => tool switch
    {
        AgentRunner.SshExec => "terminal",
        AgentRunner.SshReadFile => "file-text",
        FileTools.List or FileTools.Read => "file-text",
        FileTools.View => "image",
        FileTools.Create => "file-plus",
        AgentRunner.HttpRequest => "globe",
        AgentRunner.Mcp => "plug",
        _ when tool.StartsWith("mail_", StringComparison.Ordinal) => "mail",
        _ when tool.StartsWith("whatsapp_", StringComparison.Ordinal) => "smartphone",
        _ when tool.StartsWith("web_", StringComparison.Ordinal) => "globe",
        _ when tool.StartsWith("browser_", StringComparison.Ordinal) => "compass",
        _ => "wrench",
    };

    /// <summary>The run as the chat's script gets it: <see cref="AgentRunner.Describe"/> with the tone and the icon of the page.</summary>
    public static JsonObject Json(JsonObject run)
    {
        var status = Enum.TryParse<ToolRunStatus>((string?)run["status"], true, out var s) ? s : ToolRunStatus.Failed;
        var tool = (string?)run["tool"] ?? string.Empty;
        var exit = run["exitCode"] is JsonValue v && v.TryGetValue<int>(out var e) ? e : (int?)null;
        run["tone"] = Tone(status, tool, exit);
        run["icon"] = Icon(tool);
        return run;
    }
}
