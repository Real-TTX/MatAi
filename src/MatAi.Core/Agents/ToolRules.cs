using System.Text.RegularExpressions;
using MatAi.Core.Entities;

namespace MatAi.Core.Agents;

/// <summary>What happens with a tool call: it runs, it waits for a person, or it is refused (and never asks).</summary>
public enum ToolVerdict
{
    Run = 0,
    Ask = 1,
    Refuse = 2,
}

/// <summary>The decision about one tool call and the reason a person reads (why it waits, why it was refused).</summary>
public sealed record ToolDecision(ToolVerdict Verdict, string? Reason = null)
{
    public static readonly ToolDecision Run = new(ToolVerdict.Run);

    public static ToolDecision Ask(string reason) => new(ToolVerdict.Ask, reason);

    public static ToolDecision Refuse(string reason) => new(ToolVerdict.Refuse, reason);
}

/// <summary>What a tool of a connector does, for the rules: it only reads, it changes or sends something, or it always waits for a person.</summary>
public enum ToolEffect
{
    Read = 0,
    Change = 1,
    Always = 2,
}

/// <summary>What an MCP server says of one of its tools (its annotations; null when it says nothing).</summary>
public sealed record McpHints(bool? ReadOnly, bool? Destructive);

/// <summary>
/// The rules of an agent's tools, in one pure place (the tests hold them):
/// <list type="bullet">
/// <item>A command runs without asking only when it is one simple command (nothing chained, piped, redirected or substituted) and matches a pattern of the
/// agent's list of allowed commands; a command that changes or removes things (<see cref="ChangesSomething"/>) only when the list names it exactly (a line
/// without <c>*</c>). Everything else waits for a person.</item>
/// <item>Reading a file and an HTTP <c>GET</c>/<c>HEAD</c> run without asking; another method waits unless the list allows <c>METHOD /path</c>, and <c>DELETE</c>
/// always waits. A path that leaves the token's base address is refused.</item>
/// <item>An MCP tool that says it only reads runs; one that says it is destructive always waits; another runs when the list names it.</item>
/// <item>The tools for the files of the conversation run (<see cref="File"/>): they reach nothing else and never replace a file.</item>
/// <item><see cref="Agent.AskAlways"/> makes every call wait. A credential that is not granted is refused.</item>
/// </list>
/// </summary>
public static partial class ToolRules
{
    /// <summary>The longest command, path or request line a tool takes.</summary>
    public const int MaxInput = 4000;

    /// <summary>Programs that change or remove something, whatever their arguments.</summary>
    private static readonly HashSet<string> Changing = new(StringComparer.Ordinal)
    {
        "rm", "rmdir", "mv", "cp", "dd", "shred", "truncate", "mkfs", "fdisk", "parted", "wipefs", "mount", "umount", "swapoff",
        "shutdown", "reboot", "poweroff", "halt", "init", "telinit",
        "kill", "killall", "pkill",
        "chmod", "chown", "chgrp", "chattr", "ln", "touch", "tee", "mkdir", "install",
        "useradd", "userdel", "usermod", "groupadd", "groupdel", "passwd", "chpasswd", "visudo", "crontab",
        "iptables", "ip6tables", "nft", "ufw", "firewall-cmd",
        "apt", "apt-get", "dpkg", "yum", "dnf", "rpm", "apk", "pacman", "snap", "zypper", "pip", "pip3", "npm", "gem",
        "sed", "perl", "python", "python3", "node", "bash", "sh", "zsh", "eval", "exec", "xargs", "nohup", "su", "sudo", "doas",
        "wget", "curl", "scp", "rsync", "nc", "ncat", "netcat", "socat", "telnet", "ssh", "sftp", "ftp",
    };

    /// <summary>Programs whose first argument decides whether they change something: those sub-commands do.</summary>
    private static readonly Dictionary<string, HashSet<string>> ChangingSubcommands = new(StringComparer.Ordinal)
    {
        ["systemctl"] = ["start", "stop", "restart", "reload", "enable", "disable", "mask", "unmask", "kill", "daemon-reload", "isolate", "set-default", "edit", "reboot", "poweroff"],
        ["service"] = ["start", "stop", "restart", "reload"],
        ["docker"] = ["rm", "rmi", "stop", "kill", "restart", "start", "run", "exec", "prune", "system", "volume", "network", "compose", "pull", "push", "update", "rename", "cp", "commit", "build", "image", "container", "swarm", "service", "stack", "secret", "config", "plugin", "login", "logout", "tag", "create", "pause", "unpause", "load", "import", "save"],
        ["podman"] = ["rm", "rmi", "stop", "kill", "restart", "start", "run", "exec", "prune", "system", "volume", "network", "pull", "push", "build"],
        ["kubectl"] = ["delete", "apply", "create", "edit", "patch", "replace", "scale", "rollout", "drain", "cordon", "uncordon", "taint", "label", "annotate", "exec", "cp", "set"],
        ["git"] = ["push", "reset", "clean", "checkout", "switch", "merge", "rebase", "commit", "pull", "stash", "rm", "mv", "restore", "tag", "branch", "cherry-pick", "revert", "am", "apply"],
        ["journalctl"] = ["--vacuum-size", "--vacuum-time", "--vacuum-files", "--rotate"],
        ["find"] = ["-delete", "-exec", "-execdir", "-ok", "-okdir", "-fprint", "-fprintf", "-fls"],
        ["sort"] = ["-o", "--output"],
    };

    /// <summary>
    /// Whether a shell command may run without asking, must wait, or is refused. <paramref name="command"/> is what the model asked for, as it will run.
    /// </summary>
    public static ToolDecision Command(Agent agent, string? command)
    {
        var text = command?.Trim() ?? string.Empty;
        if (text.Length == 0)
        {
            return ToolDecision.Refuse("The command is empty.");
        }

        if (text.Length > MaxInput)
        {
            return ToolDecision.Refuse($"The command is longer than {MaxInput} characters.");
        }

        if (text.Any(c => char.IsControl(c) && c != '\t' && c != '\n'))
        {
            return ToolDecision.Refuse("The command holds control characters.");
        }

        if (agent.AskAlways)
        {
            return ToolDecision.Ask("This agent asks before every tool.");
        }

        var segments = Segments(text);
        if (segments is null)
        {
            return ToolDecision.Ask("The command redirects, substitutes or backgrounds something, or has more than one line, so it is checked by a person.");
        }

        if (segments.Count > 1)
        {
            // A pipe or a chain runs by itself only when every part would: on the list, and none of them changes something.
            foreach (var segment in segments)
            {
                if (ChangesSomething(segment) is { } changing)
                {
                    return ToolDecision.Ask($"A part of it can change or remove something ({changing}).");
                }

                if (!Allowed(agent, Collapse(segment)))
                {
                    return ToolDecision.Ask($"A part of it is not on the agent's list of allowed commands ({Collapse(segment)}).");
                }
            }

            return ToolDecision.Run;
        }

        var line = Collapse(text);
        if (ChangesSomething(text) is { } program)
        {
            // Only a line of the list without * (the exact command, named by a person) lets a change run without asking.
            return agent.AllowedList.Any(p => !p.Contains('*') && Collapse(p) == line)
                ? ToolDecision.Run
                : ToolDecision.Ask($"It can change or remove something ({program}).");
        }

        return Allowed(agent, line)
            ? ToolDecision.Run
            : ToolDecision.Ask("It is not on the agent's list of allowed commands.");
    }

    /// <summary>Reading a file: it runs without asking (a read changes nothing), unless the agent asks always.</summary>
    public static ToolDecision ReadFile(Agent agent, string? path)
    {
        var text = path?.Trim() ?? string.Empty;
        if (text.Length == 0)
        {
            return ToolDecision.Refuse("The path is empty.");
        }

        if (text.Length > MaxInput || text.Any(char.IsControl))
        {
            return ToolDecision.Refuse("The path is too long or holds control characters.");
        }

        return agent.AskAlways ? ToolDecision.Ask("This agent asks before every tool.") : ToolDecision.Run;
    }

    /// <summary>
    /// An HTTP request with an API token: <paramref name="path"/> must stay under <paramref name="baseUrl"/> (the token never goes anywhere else); a read runs,
    /// a change waits unless the list allows it, a delete always waits.
    /// </summary>
    public static ToolDecision Http(Agent agent, string? baseUrl, string? method, string? path, out Uri? url)
    {
        url = null;
        var verb = (method ?? "GET").Trim().ToUpperInvariant();
        if (verb is not ("GET" or "HEAD" or "POST" or "PUT" or "PATCH" or "DELETE"))
        {
            return ToolDecision.Refuse($"The method {verb} is not offered (GET, HEAD, POST, PUT, PATCH, DELETE).");
        }

        url = Resolve(baseUrl, path);
        if (url is null)
        {
            return ToolDecision.Refuse("The path must be a path under the API's address (no other host, no ..).");
        }

        if (agent.AskAlways)
        {
            return ToolDecision.Ask("This agent asks before every tool.");
        }

        if (verb is "GET" or "HEAD")
        {
            return ToolDecision.Run;
        }

        if (verb == "DELETE")
        {
            return ToolDecision.Ask("A DELETE removes something.");
        }

        var line = verb + " " + url.AbsolutePath;
        return Allowed(agent, line) ? ToolDecision.Run : ToolDecision.Ask($"{verb} changes something and is not on the agent's list.");
    }

    /// <summary>A tool of an MCP server: by what the server says of it, then the agent's list (the tool's name).</summary>
    public static ToolDecision Mcp(Agent agent, string toolName, McpHints hints)
    {
        if (agent.AskAlways)
        {
            return ToolDecision.Ask("This agent asks before every tool.");
        }

        if (hints.Destructive == true)
        {
            return ToolDecision.Ask("The server says this tool can remove or overwrite something.");
        }

        if (hints.ReadOnly == true)
        {
            return ToolDecision.Run;
        }

        return Allowed(agent, toolName) ? ToolDecision.Run : ToolDecision.Ask("The tool can change something and is not on the agent's list.");
    }

    /// <summary>
    /// A tool of a connector (mail, WhatsApp, web, browser) by what it does: a <see cref="ToolEffect.Read"/> runs; a <see cref="ToolEffect.Change"/> (it sends, moves,
    /// clicks, types) runs only when every one of <paramref name="lines"/> is allowed by a line of the agent's list that starts with the tool's name
    /// (<c>mail_send *@example.com</c>, <c>whatsapp_send 4917*</c>, <c>browser_click *</c>: a bare <c>*</c> never allows a connector); a
    /// <see cref="ToolEffect.Always"/> always waits.
    /// </summary>
    public static ToolDecision Connector(Agent agent, string tool, ToolEffect effect, params string[] lines)
    {
        if (lines.Any(l => l.Length > MaxInput * 2 || l.Any(c => c is '\r' or '\n' or '\0')))
        {
            return ToolDecision.Refuse("The call is too long or holds line breaks where it must not.");
        }

        if (agent.AskAlways)
        {
            return ToolDecision.Ask("This agent asks before every tool.");
        }

        switch (effect)
        {
            case ToolEffect.Read:
                return ToolDecision.Run;
            case ToolEffect.Always:
                return ToolDecision.Ask($"{tool} always waits for a person.");
        }

        var own = agent.AllowedList.Select(Collapse).Where(p => p == tool || p.StartsWith(tool + " ", StringComparison.Ordinal)).ToList();
        var checks = lines.Length == 0 ? [tool] : lines.Select(l => Collapse(tool + " " + l)).ToArray();
        return checks.All(line => own.Any(pattern => Matches(pattern, line)))
            ? ToolDecision.Run
            : ToolDecision.Ask($"{tool} sends, changes or acts in your name and is not on the agent's list.");
    }

    /// <summary>
    /// A built-in tool for the files of the conversation: reading, looking and making a new file run (nothing leaves the conversation and nothing is replaced).
    /// What <c>file_create</c> makes is text: another extension, an empty content or more than its cap is refused.
    /// </summary>
    public static ToolDecision File(Agent agent, string tool, string? name = null, string? content = null)
    {
        if (tool == FileTools.Create)
        {
            var extension = Path.GetExtension(Files.FileTypes.CleanName(name));
            if (string.IsNullOrWhiteSpace(name) || !Files.FileTypes.IsTextExtension(extension))
            {
                return ToolDecision.Refuse("file_create makes text files: name one with an extension such as .md, .txt, .csv, .json, .html, .xml, .svg, .yaml or that of source code.");
            }

            if (string.IsNullOrEmpty(content))
            {
                return ToolDecision.Refuse("The file has no content.");
            }

            if (System.Text.Encoding.UTF8.GetByteCount(content) > FileTools.MaxCreateBytes)
            {
                return ToolDecision.Refuse("The file is larger than 1 MB.");
            }
        }

        return agent.AskAlways ? ToolDecision.Ask("This agent asks before every tool.") : ToolDecision.Run;
    }

    /// <summary>
    /// The simple commands of a pipe or a chain (split at <c>|</c>, <c>||</c>, <c>&amp;&amp;</c> and <c>;</c> outside quotes), or null when the command does what a
    /// list of patterns cannot judge: a redirection, a background job, a substitution, a second line.
    /// </summary>
    public static IReadOnlyList<string>? Segments(string command)
    {
        var parts = new List<string>();
        var current = new System.Text.StringBuilder();
        var quote = '\0';
        for (var i = 0; i < command.Length; i++)
        {
            var c = command[i];
            if (quote == '\'')
            {
                current.Append(c);
                if (c == '\'')
                {
                    quote = '\0';
                }

                continue;
            }

            if (c == '\\')
            {
                current.Append(c);
                if (i + 1 < command.Length)
                {
                    current.Append(command[++i]);
                }

                continue;
            }

            if (c == '`' || (c == '$' && i + 1 < command.Length && command[i + 1] == '('))
            {
                return null;
            }

            if (quote == '"')
            {
                current.Append(c);
                if (c == '"')
                {
                    quote = '\0';
                }

                continue;
            }

            if (c is '\'' or '"')
            {
                quote = c;
                current.Append(c);
                continue;
            }

            if (c is '>' or '<' or '\n')
            {
                return null;
            }

            var two = i + 1 < command.Length ? command.Substring(i, 2) : string.Empty;
            if (two is "&&" or "||")
            {
                parts.Add(current.ToString());
                current.Clear();
                i++;
                continue;
            }

            if (c == '&')
            {
                return null;
            }

            if (c is '|' or ';')
            {
                parts.Add(current.ToString());
                current.Clear();
                continue;
            }

            current.Append(c);
        }

        parts.Add(current.ToString());
        var trimmed = parts.Select(p => p.Trim()).ToList();
        return trimmed.Any(p => p.Length == 0) ? null : trimmed;
    }

    /// <summary>Whether a command does more than one simple thing: a separator, a pipe, a redirection, a background job, a substitution or a second line.</summary>
    public static bool Chains(string command)
    {
        var quote = '\0';
        for (var i = 0; i < command.Length; i++)
        {
            var c = command[i];
            if (quote == '\'')
            {
                if (c == '\'')
                {
                    quote = '\0';
                }

                continue;
            }

            if (c == '\\')
            {
                i++;
                continue;
            }

            if (c == '`' || (c == '$' && i + 1 < command.Length && command[i + 1] == '('))
            {
                // A substitution runs even inside double quotes.
                return true;
            }

            if (quote == '"')
            {
                if (c == '"')
                {
                    quote = '\0';
                }

                continue;
            }

            if (c is '\'' or '"')
            {
                quote = c;
                continue;
            }

            if (c is ';' or '|' or '&' or '>' or '<' or '\n')
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>The program of a simple command when it changes or removes something (also behind <c>sudo</c>, <c>env</c>, a path); null otherwise.</summary>
    public static string? ChangesSomething(string command)
    {
        var words = Words(command);
        var at = 0;
        // Variables in front (LANG=C ls) are part of the command, not the program.
        while (at < words.Count && VariableAssignment().IsMatch(words[at]))
        {
            at++;
        }

        if (at >= words.Count)
        {
            return null;
        }

        var program = words[at];
        var slash = program.LastIndexOf('/');
        if (slash >= 0)
        {
            program = program[(slash + 1)..];
        }

        if (program.StartsWith("mkfs", StringComparison.Ordinal))
        {
            return program;
        }

        if (Changing.Contains(program) || program == "env" && at + 1 < words.Count)
        {
            return program;
        }

        if (ChangingSubcommands.TryGetValue(program, out var subcommands))
        {
            foreach (var word in words.Skip(at + 1))
            {
                if (subcommands.Contains(word) || (word.StartsWith('-') && word.Contains('=') && subcommands.Contains(word[..word.IndexOf('=')])))
                {
                    return program + " " + word;
                }

                // Only the first word that is not an option decides (docker ps -a, not docker -H x rm).
                if (!word.StartsWith('-') && program is not ("find" or "journalctl" or "sort"))
                {
                    break;
                }
            }
        }

        return null;
    }

    /// <summary>Whether the agent's list allows the line: a pattern with <c>*</c> for any text, matched against the whole line (spaces collapsed).</summary>
    public static bool Allowed(Agent agent, string line)
        => agent.AllowedList.Any(pattern => Matches(Collapse(pattern), line));

    /// <summary>Whether a pattern of the list matches a line (case matters, as in a shell).</summary>
    public static bool Matches(string pattern, string line)
        => pattern.Length > 0 && Regex.IsMatch(line, "^" + string.Join(".*", pattern.Split('*').Select(Regex.Escape)) + "$", RegexOptions.CultureInvariant | RegexOptions.Singleline, TimeSpan.FromMilliseconds(100));

    /// <summary>The address of a request: the path under the base address, or null when it would leave it (another host, a scheme, a way up with ..).</summary>
    public static Uri? Resolve(string? baseUrl, string? path)
    {
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var root) || root.Scheme is not ("http" or "https"))
        {
            return null;
        }

        var relative = (path ?? string.Empty).Trim();
        if (relative.Contains("://", StringComparison.Ordinal) || relative.StartsWith("//", StringComparison.Ordinal) || relative.Contains('\\') || relative.Any(char.IsControl))
        {
            return null;
        }

        var query = string.Empty;
        var q = relative.IndexOf('?');
        if (q >= 0)
        {
            query = relative[q..];
            relative = relative[..q];
        }

        var segments = relative.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Any(s => s is "." or ".." || Uri.UnescapeDataString(s) is "." or ".." || Uri.UnescapeDataString(s).Contains('/')))
        {
            return null;
        }

        var basePath = root.AbsolutePath.TrimEnd('/');
        var builder = new UriBuilder(root) { Path = basePath + "/" + string.Join('/', segments), Query = query.TrimStart('?') };
        var result = builder.Uri;
        return result.Host == root.Host && result.Port == root.Port && result.Scheme == root.Scheme
               && (result.AbsolutePath + "/").StartsWith(basePath + "/", StringComparison.Ordinal)
            ? result
            : null;
    }

    private static string Collapse(string text) => Spaces().Replace(text.Trim(), " ");

    /// <summary>The words of a simple command (quotes taken away; good enough to find the program and its sub-command).</summary>
    private static List<string> Words(string command)
    {
        var words = new List<string>();
        var current = new System.Text.StringBuilder();
        var quote = '\0';
        var any = false;
        foreach (var c in command)
        {
            if (quote != '\0')
            {
                if (c == quote)
                {
                    quote = '\0';
                }
                else
                {
                    current.Append(c);
                }

                continue;
            }

            if (c is '\'' or '"')
            {
                quote = c;
                any = true;
                continue;
            }

            if (char.IsWhiteSpace(c))
            {
                if (current.Length > 0 || any)
                {
                    words.Add(current.ToString());
                    current.Clear();
                    any = false;
                }

                continue;
            }

            current.Append(c);
        }

        if (current.Length > 0 || any)
        {
            words.Add(current.ToString());
        }

        return words;
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]*=")]
    private static partial Regex VariableAssignment();
}
