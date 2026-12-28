using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using MailKit;
using MailKit.Security;
using MatAi.Core.Agents;
using MatAi.Core.Entities;
using MatAi.Core.Files;
using MatAi.Core.Mail;
using static MatAi.Core.Connectors.ConnectorTools;

namespace MatAi.Core.Connectors.Mail;

/// <summary>The servers of a mail provider (a preset fills them, so a person enters only the address and the password).</summary>
public sealed record MailPreset(string Id, string Label, string ImapHost, int ImapPort, MailboxSecurity ImapSecurity, string SmtpHost, int SmtpPort, MailboxSecurity SmtpSecurity, string? Note = null);

/// <summary>
/// A mailbox: <c>mail_folders</c>, <c>mail_list</c> and <c>mail_read</c> read (a mail is not marked as read), <c>mail_send</c> and <c>mail_move</c> change and wait for a
/// person unless the agent's list allows them (<c>mail_send *@example.com</c>, <c>mail_move Archive</c>). <c>mail_attachment</c> brings attachments into the
/// conversation, <c>mail_send</c> sends files of the conversation along. A read-only mailbox offers no sending and no moving. A
/// new mail can start an automation (<see cref="AutomationTrigger.Mail"/>).
/// </summary>
public sealed class MailConnector : IConnector
{
    public const string Folders = "mail_folders";
    public const string List = "mail_list";
    public const string Read = "mail_read";
    public const string Attachment = "mail_attachment";
    public const string Send = "mail_send";
    public const string Move = "mail_move";

    /// <summary>The most bytes of files that go with one mail (most servers take 25 MB, encoded).</summary>
    public const long MaxFiles = 20L * 1024 * 1024;

    private const string Arg = "mailbox";

    public static readonly IReadOnlyList<MailPreset> Presets =
    [
        new("gmail", "Gmail", "imap.gmail.com", 993, MailboxSecurity.Ssl, "smtp.gmail.com", 465, MailboxSecurity.Ssl,
            "Gmail wants an app password: Google account → Security → 2-Step Verification → App passwords."),
        new("icloud", "iCloud Mail", "imap.mail.me.com", 993, MailboxSecurity.Ssl, "smtp.mail.me.com", 587, MailboxSecurity.StartTls,
            "iCloud wants an app-specific password (account.apple.com → Sign-In and Security). The user name is the address before @icloud.com."),
        new("gmx", "GMX", "imap.gmx.net", 993, MailboxSecurity.Ssl, "mail.gmx.net", 587, MailboxSecurity.StartTls, "Switch on IMAP in GMX's settings (POP3 & IMAP)."),
        new("webde", "WEB.DE", "imap.web.de", 993, MailboxSecurity.Ssl, "smtp.web.de", 587, MailboxSecurity.StartTls, "Switch on IMAP in WEB.DE's settings (POP3 & IMAP)."),
        new("tonline", "Telekom (t-online.de)", "secureimap.t-online.de", 993, MailboxSecurity.Ssl, "securesmtp.t-online.de", 465, MailboxSecurity.Ssl,
            "Telekom wants its mail password (not the password of the customer centre)."),
        new("ionos", "IONOS", "imap.ionos.de", 993, MailboxSecurity.Ssl, "smtp.ionos.de", 465, MailboxSecurity.Ssl),
        new("posteo", "Posteo", "posteo.de", 993, MailboxSecurity.Ssl, "posteo.de", 465, MailboxSecurity.Ssl),
        new("mailboxorg", "mailbox.org", "imap.mailbox.org", 993, MailboxSecurity.Ssl, "smtp.mailbox.org", 465, MailboxSecurity.Ssl),
    ];

    private static readonly IReadOnlyList<ConnectorOption> Security =
    [
        new("ssl", "TLS (SSL)"),
        new("starttls", "STARTTLS"),
        new("none", "None (only in the local network)"),
    ];

    private readonly IMailboxClient _client;

    public MailConnector(IMailboxClient client) => _client = client;

    public CredentialKind Kind => CredentialKind.Mailbox;

    public string Label => "Mailbox";

    public string Summary => "Mailbox: read and send mail (Gmail, iCloud, GMX, WEB.DE … or any IMAP server)";

    public IReadOnlyList<string> Tools { get; } = [Folders, List, Read, Attachment, Send, Move];

    public IReadOnlyList<ConnectorField> Fields { get; } =
    [
        new("provider", "Provider", ConnectorFieldType.Select)
        {
            Options = [.. Presets.Select(p => new ConnectorOption(p.Id, p.Label)), new("other", "Another server (IMAP and SMTP)")],
            Default = "gmail", Required = true,
            Hint = "Microsoft accounts (Outlook.com, Microsoft 365) allow only their own sign-in, which MatAi does not offer yet.",
        },
        new("address", "Address", ConnectorFieldType.Email) { Required = true, Mono = true, Placeholder = "me@gmail.com", MaxLength = 254, Hint = "The mailbox, and the sender of what the agent sends." },
        new("password", "Password", ConnectorFieldType.Secret)
        {
            SecretSlot = 1, Required = true,
            Hint = "Gmail and iCloud: an app password, not the password of the account. It is encrypted and never shown again.",
        },
        new("username", "User name") { Mono = true, MaxLength = 254, Hint = "Empty: the address." },
        new("displayName", "Sender name") { MaxLength = 100, Hint = "Optional: the name the recipients see." },
        new("readOnly", "Read only", ConnectorFieldType.Check) { Hint = "The agents may only read: no sending, no moving." },
        new("imapHost", "IMAP server") { ShowIf = "provider", ShowValues = "other", Mono = true, MaxLength = 255, Placeholder = "imap.example.com" },
        new("imapPort", "IMAP port", ConnectorFieldType.Number) { ShowIf = "provider", ShowValues = "other", Hint = "Empty: 993 (TLS), 143 otherwise." },
        new("imapSecurity", "IMAP security", ConnectorFieldType.Select) { ShowIf = "provider", ShowValues = "other", Options = Security, Default = "ssl" },
        new("smtpHost", "SMTP server") { ShowIf = "provider", ShowValues = "other", Mono = true, MaxLength = 255, Placeholder = "smtp.example.com" },
        new("smtpPort", "SMTP port", ConnectorFieldType.Number) { ShowIf = "provider", ShowValues = "other", Hint = "Empty: 465 (TLS), 587 (STARTTLS)." },
        new("smtpSecurity", "SMTP security", ConnectorFieldType.Select) { ShowIf = "provider", ShowValues = "other", Options = Security, Default = "ssl" },
    ];

    public void Validate(ConnectorSettings settings, SecretState secrets, Credential? current, List<(string Field, string Message)> errors)
    {
        var provider = settings.Get("provider", "gmail");
        if (provider != "other" && Presets.All(p => p.Id != provider))
        {
            errors.Add(("provider", "Choose a provider."));
        }

        if (MailAddresses.Parse(settings["address"]) is not { Error: null, Addresses.Count: 1 })
        {
            errors.Add(("address", "Enter one mail address."));
        }

        if (!secrets.Secret)
        {
            errors.Add(("password", "Enter the password."));
        }

        if (provider == "other")
        {
            foreach (var (host, port) in new[] { ("imapHost", "imapPort"), ("smtpHost", "smtpPort") })
            {
                if (string.IsNullOrWhiteSpace(settings[host]) || settings[host]!.Contains(' ') || settings[host]!.Contains('/'))
                {
                    errors.Add((host, "Enter the name of the server."));
                }

                if (settings[port] is not null && settings.Int(port) is not (>= 1 and <= 65535))
                {
                    errors.Add((port, "The port is a number from 1 to 65535."));
                }
            }
        }
        else
        {
            foreach (var key in new[] { "imapHost", "imapPort", "imapSecurity", "smtpHost", "smtpPort", "smtpSecurity" })
            {
                settings[key] = null;
            }
        }
    }

    public string TargetOf(Credential credential)
    {
        var s = ConnectorSettings.Of(credential);
        return s.Get("address", credential.Name) + (s.Bool("readOnly") ? " (read only)" : string.Empty);
    }

    /// <summary>The servers and the sign-in of a mailbox, from its settings and its secret.</summary>
    public static MailboxAccount AccountOf(UnlockedCredential credential)
    {
        var s = ConnectorSettings.Of(credential.Credential);
        var address = s.Get("address", string.Empty);
        var preset = Presets.FirstOrDefault(p => p.Id == s["provider"]);
        var imapSecurity = preset?.ImapSecurity ?? SecurityOf(s["imapSecurity"]);
        var smtpSecurity = preset?.SmtpSecurity ?? SecurityOf(s["smtpSecurity"]);
        return new MailboxAccount(
            preset?.ImapHost ?? s.Get("imapHost", string.Empty),
            preset?.ImapPort ?? s.Int("imapPort") ?? (imapSecurity == MailboxSecurity.Ssl ? 993 : 143),
            imapSecurity,
            preset?.SmtpHost ?? s.Get("smtpHost", string.Empty),
            preset?.SmtpPort ?? s.Int("smtpPort") ?? (smtpSecurity == MailboxSecurity.Ssl ? 465 : 587),
            smtpSecurity,
            s.Get("username", address),
            credential.Secret ?? string.Empty,
            address,
            s["displayName"]);
    }

    public static bool IsReadOnly(Credential credential) => ConnectorSettings.Of(credential).Bool("readOnly");

    public IEnumerable<ToolOffer> Offer(IReadOnlyList<Credential> granted)
    {
        var list = ConnectorTools.List(granted, TargetOf);
        var box = Connection(granted, "The mailbox.");
        yield return Offer(Folders, $"List the folders of a mailbox. Mailboxes: {list}.", new JsonObject { [Arg] = box.DeepClone() });
        yield return Offer(List, $"List the newest mails of a folder (newest first) with their id, date, sender and subject; only unread ones or those that contain a word. Mailboxes: {list}.",
            new JsonObject
            {
                [Arg] = box.DeepClone(),
                ["folder"] = String("The folder (default INBOX)."),
                ["unread_only"] = Boolean("Only mails not read yet."),
                ["search"] = String("Only mails whose subject, sender or text contains this."),
                ["count"] = Integer("How many (1 to 50, default 15)."),
            });
        yield return Offer(Read, "Read one mail: its headers, its text and the list of its attachments (it is not marked as read).", new JsonObject
        {
            [Arg] = box.DeepClone(),
            ["id"] = Integer("The id of the mail from mail_list."),
            ["folder"] = String("Its folder (default INBOX)."),
        }, "id");
        yield return Offer(Attachment, "Bring attachments of a mail into this conversation as files, to read them, look at them or send them on.", new JsonObject
        {
            [Arg] = box.DeepClone(),
            ["id"] = Integer("The id of the mail."),
            ["folder"] = String("Its folder (default INBOX)."),
            ["numbers"] = ConnectorTools.Files("The numbers of the attachments from mail_read; without them all."),
        }, "id") with { NeedsFiles = true };
        var writable = granted.Where(c => !IsReadOnly(c)).ToList();
        if (writable.Count == 0)
        {
            yield break;
        }

        var writeBox = Connection(writable, "The mailbox to send from.");
        yield return Offer(Send, "Send a mail from the mailbox (plain text). To answer a mail, give its id as reply_to: the subject and the thread follow. Waits for a person unless allowed.",
            new JsonObject
            {
                [Arg] = writeBox.DeepClone(),
                ["to"] = Strings("The recipients' addresses."),
                ["cc"] = Strings("Optional: copies."),
                ["subject"] = String("The subject (for a reply it may be empty)."),
                ["body"] = String("The text of the mail."),
                ["reply_to"] = Integer("Optional: the id of the mail this answers (in INBOX, or reply_folder)."),
                ["reply_folder"] = String("Optional: the folder of that mail."),
                ["files"] = ConnectorTools.Files("Optional: the ids of files of this conversation to attach (20 MB together)."),
            }, "to", "body");
        yield return Offer(Move, "Move a mail into another folder (e.g. Archive). Waits for a person unless allowed.", new JsonObject
        {
            [Arg] = writeBox.DeepClone(),
            ["id"] = Integer("The id of the mail."),
            ["folder"] = String("Where it is now (default INBOX)."),
            ["to"] = String("The folder to move it to."),
        }, "id", "to");
    }

    private ToolOffer Offer(string name, string description, JsonObject properties, params string[] required)
        => new(name, name, Function(name, description, properties, [Arg, .. required]), Kind: Kind, CredentialArg: Arg);

    public ConnectorPlan Plan(Agent agent, string tool, Credential credential, JsonObject args) => Plan(agent, tool, credential, args, []);

    public ConnectorPlan Plan(Agent agent, string tool, Credential credential, JsonObject args, IReadOnlyList<ChatFile> files)
    {
        var folder = Folder(args, "folder");
        var mailbox = TargetOf(credential);
        switch (tool)
        {
            case Folders:
                return new ConnectorPlan(ToolRules.Connector(agent, tool, ToolEffect.Read), "folders", mailbox);
            case List:
                return new ConnectorPlan(ToolRules.Connector(agent, tool, ToolEffect.Read), Cut($"{folder}{(Bool(args, "unread_only") ? ", unread" : string.Empty)}{(Text(args, "search") is { Length: > 0 } q ? ", search: " + q : string.Empty)}", 8000), mailbox);
            case Read:
                return Int(args, "id") is { } id and > 0
                    ? new ConnectorPlan(ToolRules.Connector(agent, tool, ToolEffect.Read), $"{folder}:{id}", mailbox)
                    : new ConnectorPlan(ToolDecision.Refuse("Name the mail by its id from mail_list."), folder, mailbox);
            case Attachment:
                var numbers = Ids(args, "numbers");
                return Int(args, "id") is not (> 0 and var mail) ? new ConnectorPlan(ToolDecision.Refuse("Name the mail by its id from mail_list."), folder, mailbox)
                    : numbers.Contains(0) ? new ConnectorPlan(ToolDecision.Refuse("Name the attachments by their numbers from mail_read."), $"{folder}:{mail}", mailbox)
                    : new ConnectorPlan(ToolRules.Connector(agent, tool, ToolEffect.Read),
                        Cut($"{folder}:{mail}, {(numbers.Count == 0 ? "all attachments" : (numbers.Count == 1 ? "attachment " : "attachments ") + string.Join(", ", numbers))}", 8000), mailbox);
        }

        if (IsReadOnly(credential))
        {
            return new ConnectorPlan(ToolDecision.Refuse($"{credential.Name} is read only."), tool, mailbox);
        }

        if (tool == Move)
        {
            var to = Text(args, "to").Trim();
            return Int(args, "id") is { } id and > 0 && to.Length > 0
                ? new ConnectorPlan(ToolRules.Connector(agent, tool, ToolEffect.Change, to), Cut($"{folder}:{id} → {to}", 8000), mailbox)
                : new ConnectorPlan(ToolDecision.Refuse("Name the mail by its id and the folder to move it to."), folder, mailbox);
        }

        var recipients = ConnectorTools.List(args, "to").Concat(ConnectorTools.List(args, "cc")).ToList();
        var parsed = MailAddresses.Parse(string.Join(", ", recipients));
        if (recipients.Count == 0 || parsed.Error is not null)
        {
            return new ConnectorPlan(ToolDecision.Refuse(parsed.Error ?? "Name at least one recipient."), Cut(string.Join(", ", recipients), 8000), mailbox);
        }

        var subject = Text(args, "subject");
        var input = $"to {string.Join(", ", parsed.Addresses)}: {(subject.Length > 0 ? subject : Int(args, "reply_to") is { } r ? "(reply to " + r + ")" : "(no subject)")}";
        var (chosen, error) = ConnectorFiles.Choose(Ids(args, "files"), files);
        if (error is null && chosen.Sum(f => f.Size) > MaxFiles)
        {
            error = $"The files are {ChatFileService.Size(chosen.Sum(f => f.Size))} together; a mail takes {ChatFileService.Size(MaxFiles)}.";
        }

        // Who approves must see what goes out: a long subject never pushes the files off the line.
        var attached = chosen.Count == 0 ? string.Empty : "\nAttached: " + string.Join(", ", chosen.Select(ConnectorFiles.Named));
        input = Cut(input, 8000 - attached.Length) + attached;
        return new ConnectorPlan(error is null ? ToolRules.Connector(agent, tool, ToolEffect.Change, [.. parsed.Addresses.Select(a => a.ToLowerInvariant())]) : ToolDecision.Refuse(error), input, mailbox);
    }

    public async Task<ToolOutcome> RunAsync(string tool, UnlockedCredential credential, JsonObject args, ToolContext context, CancellationToken ct)
    {
        var account = AccountOf(credential);
        var folder = Folder(args, "folder");
        try
        {
            switch (tool)
            {
                case Folders:
                    return Done(string.Join('\n', await _client.FoldersAsync(account, context.Timeout, ct)), context.Limit);
                case List:
                    var mails = await _client.ListAsync(account, folder, Bool(args, "unread_only"), Text(args, "search"), Int(args, "count") ?? 15, context.Timeout, ct);
                    if (mails.Count == 0)
                    {
                        return new ToolOutcome(ToolRunStatus.Done, "No mails.");
                    }

                    var list = new StringBuilder();
                    foreach (var m in mails)
                    {
                        list.Append("id ").Append(m.Uid).Append(" · ").Append(m.Date.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)).Append(m.Seen ? string.Empty : " · unread")
                            .Append(m.HasAttachments ? " · attachment" : string.Empty).Append('\n')
                            .Append("  From: ").Append(m.From).Append('\n').Append("  Subject: ").Append(m.Subject).Append('\n');
                    }

                    return Done(list.ToString(), context.Limit);
                case Read:
                    var mail = await _client.ReadAsync(account, folder, (uint)(Int(args, "id") ?? 0), context.Timeout, ct);
                    return mail is null ? ToolOutcome.Failed($"There is no mail {Int(args, "id")} in {folder}.") : Done(Render(mail), context.Limit);
                case Attachment:
                    return await BringAsync(account, folder, args, context, ct);
                case Move:
                    var moved = await _client.MoveAsync(account, folder, (uint)(Int(args, "id") ?? 0), Text(args, "to").Trim(), context.Timeout, ct);
                    return moved ? new ToolOutcome(ToolRunStatus.Done, $"Moved to {Text(args, "to").Trim()}.") : ToolOutcome.Failed($"There is no mail {Int(args, "id")} in {folder}.");
                case Send:
                    var attached = new List<MailFile>();
                    try
                    {
                        foreach (var fileId in Ids(args, "files"))
                        {
                            if (await context.Files.GetAsync(fileId, ct) is not { } file || context.Files.Open(file) is not { } bytes)
                            {
                                return ToolOutcome.Failed($"File {fileId} is gone. The mail was not sent.");
                            }

                            attached.Add(new MailFile(file.Name, file.MediaType, bytes));
                        }

                        var outgoing = await OutgoingAsync(account, args, context, ct) with { Files = attached };
                        await _client.SendAsync(account, outgoing, context.Timeout, ct);
                        return new ToolOutcome(ToolRunStatus.Done, $"Sent to {string.Join(", ", outgoing.To.Concat(outgoing.Cc))}: {outgoing.Subject}"
                            + (attached.Count == 0 ? string.Empty : $" (attached: {string.Join(", ", attached.Select(f => f.Name))})"));
                    }
                    finally
                    {
                        attached.ForEach(f => f.Content.Dispose());
                    }

                default:
                    return ToolOutcome.Failed("Unknown tool.");
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new ToolOutcome(ToolRunStatus.TimedOut, "The mail server did not answer in time.");
        }
        catch (Exception ex) when (ex is MailKit.ProtocolException or MailKit.CommandException or AuthenticationException or System.Net.Sockets.SocketException or IOException
                                       or SslHandshakeException or FolderNotFoundException or MimeKit.ParseException)
        {
            return ToolOutcome.Failed(Explain(ex));
        }
    }

    public async Task<ConnectorTest> TestAsync(UnlockedCredential credential, CancellationToken ct)
    {
        try
        {
            return new ConnectorTest(true, await _client.TestAsync(AccountOf(credential), TimeSpan.FromSeconds(20), ct));
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return new ConnectorTest(false, Explain(ex));
        }
    }

    private async Task<ToolOutcome> BringAsync(MailboxAccount account, string folder, JsonObject args, ToolContext context, CancellationToken ct)
    {
        var id = Int(args, "id") ?? 0;
        var found = await _client.AttachmentsAsync(account, folder, (uint)Math.Max(0, id), context.Timeout, ct);
        if (found is null)
        {
            return ToolOutcome.Failed($"There is no mail {id} in {folder}.");
        }

        if (found.Files.Count == 0)
        {
            return ToolOutcome.Failed($"Mail {id} has no attachments.");
        }

        var numbers = Ids(args, "numbers");
        if (numbers.FirstOrDefault(n => found.Files.All(f => f.Info.Number != n)) is > 0 and var unknown)
        {
            return ToolOutcome.Failed($"Mail {id} has no attachment {unknown}; it has {found.Files.Count}.");
        }

        var wanted = found.Files.Where(f => numbers.Count == 0 ? !f.Info.IsDecoration : numbers.Contains(f.Info.Number)).ToList();
        var (ids, notes) = await ConnectorFiles.TakeAsync(wanted, f => f.Info.Name, async f =>
        {
            await using var content = f.Content;
            return f.Info.Size > ChatFileService.MaxFileBytes
                ? new FileSaved(null, $"The file is larger than {ChatFileService.Size(ChatFileService.MaxFileBytes)}.")
                : await ConnectorFiles.OnceAsync(context.Files, f.Info.Name, content, ChatFileSource.Mail, f.Info.MediaType, ct);
        });
        var text = (ids.Count == 0 ? "Nothing was brought." : $"Brought {ids.Count} attachment{(ids.Count == 1 ? string.Empty : "s")} of mail {id}.") + string.Concat(notes.Select(n => "\n" + n));
        return new ToolOutcome(ids.Count == 0 ? ToolRunStatus.Failed : ToolRunStatus.Done, text) { Files = ids };
    }

    /// <summary>A mail as the model reads it.</summary>
    public static string Render(MailMessage mail)
    {
        var text = new StringBuilder();
        text.Append("id ").Append(mail.Uid).Append(" in ").Append(mail.Folder).Append('\n')
            .Append("Date: ").Append(mail.Date.ToString("yyyy-MM-dd HH:mm zzz", CultureInfo.InvariantCulture)).Append('\n')
            .Append("From: ").Append(mail.From).Append('\n')
            .Append("To: ").Append(mail.To).Append('\n');
        if (mail.Cc.Length > 0)
        {
            text.Append("Cc: ").Append(mail.Cc).Append('\n');
        }

        text.Append("Subject: ").Append(mail.Subject).Append('\n');
        if (mail.Attachments.Count > 0)
        {
            text.Append("Attachments:\n");
            foreach (var a in mail.Attachments.Take(50))
            {
                text.Append("  ").Append(a.Number).Append(". ").Append(a.Name).Append(" (").Append(a.MediaType).Append(", ").Append(ChatFileService.Size(a.Size)).Append(a.Inline ? ", in the text)" : ")").Append('\n');
            }
        }

        return text.Append('\n').Append(mail.Text).ToString();
    }

    /// <summary>What a failure of the mail server means for a person.</summary>
    public static string Explain(Exception ex) => ex switch
    {
        AuthenticationException => "The mail server refused the sign-in: check the user name and the password (Gmail and iCloud want an app password).",
        SslHandshakeException => "The secure connection failed: check the server, the port and the security.",
        System.Net.Sockets.SocketException => "The mail server could not be reached: check its name and port.",
        FolderNotFoundException => "There is no such folder (mail_folders lists them).",
        _ => "The mail server: " + ex.Message,
    };

    private async Task<MailDraft> OutgoingAsync(MailboxAccount account, JsonObject args, ToolContext context, CancellationToken ct)
    {
        var to = MailAddresses.Parse(string.Join(", ", ConnectorTools.List(args, "to"))).Addresses;
        var cc = MailAddresses.Parse(string.Join(", ", ConnectorTools.List(args, "cc"))).Addresses;
        var subject = Text(args, "subject").Trim();
        string? inReplyTo = null;
        string? references = null;
        if (Int(args, "reply_to") is { } replyTo and > 0)
        {
            var original = await _client.ReadAsync(account, Folder(args, "reply_folder"), (uint)replyTo, context.Timeout, ct);
            if (original is not null)
            {
                inReplyTo = original.MessageId;
                references = original.References;
                if (subject.Length == 0)
                {
                    subject = original.Subject.StartsWith("Re:", StringComparison.OrdinalIgnoreCase) ? original.Subject : "Re: " + original.Subject;
                }
            }
        }

        return new MailDraft(to, cc, subject, Text(args, "body"), inReplyTo, references);
    }

    private static string Folder(JsonObject args, string key) => Text(args, key).Trim() is { Length: > 0 } f ? f : "INBOX";

    private static MailboxSecurity SecurityOf(string? value) => value switch
    {
        "starttls" => MailboxSecurity.StartTls,
        "none" => MailboxSecurity.None,
        _ => MailboxSecurity.Ssl,
    };

    private static ToolOutcome Done(string text, int limit)
        => text.Length <= limit ? new ToolOutcome(ToolRunStatus.Done, text) : new ToolOutcome(ToolRunStatus.Done, text[..limit], Truncated: true);
}
