using MailKit;
using MailKit.Net.Imap;
using MailKit.Net.Smtp;
using MailKit.Search;
using MailKit.Security;
using MatAi.Core.Connectors.Web;
using MatAi.Core.Files;
using MimeKit;
using MimeKit.IO;

namespace MatAi.Core.Connectors.Mail;

/// <summary>How a mail server is reached: TLS from the start, STARTTLS, or (only on a local network) without.</summary>
public enum MailboxSecurity
{
    Ssl = 0,
    StartTls = 1,
    None = 2,
}

/// <summary>A mailbox with its secret, for a tool that is about to use it.</summary>
public sealed record MailboxAccount(
    string ImapHost, int ImapPort, MailboxSecurity ImapSecurity,
    string SmtpHost, int SmtpPort, MailboxSecurity SmtpSecurity,
    string Username, string Password, string Address, string? DisplayName);

/// <summary>A mail in a list: its UID in the folder, the date, who wrote it to whom, the subject, whether it was read, the start of its text.</summary>
public sealed record MailSummary(uint Uid, DateTimeOffset Date, string From, string To, string Subject, bool Seen, bool HasAttachments);

/// <summary>
/// An attachment of a mail: its number in the mail (from 1), the name, the type its sender named, the size. <see cref="Inline"/>: it is shown in the text (a photo an
/// iPhone sends, a logo of a signature), not named as an attachment.
/// </summary>
public sealed record MailAttachment(int Number, string Name, string MediaType, long Size, bool Inline = false)
{
    /// <summary>A small picture in the text of a mail, as signatures have them: nobody means it as an attachment.</summary>
    public bool IsDecoration => Inline && Size < 10 * 1024 && MediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase);
}

/// <summary>An attachment with its bytes (the reader disposes the stream).</summary>
public sealed record MailAttachmentContent(MailAttachment Info, Stream Content);

/// <summary>The attachments of one mail, all of them, with the Message-ID that says which mail it was.</summary>
public sealed record MailAttachments(string MessageId, IReadOnlyList<MailAttachmentContent> Files);

/// <summary>A file to send with a mail; the bytes are read when the mail goes out.</summary>
public sealed record MailFile(string Name, string MediaType, Stream Content);

/// <summary>A whole mail as the tools give it to the model (the text and what is attached, never the attachments themselves).</summary>
public sealed record MailMessage(
    uint Uid, string Folder, string MessageId, DateTimeOffset Date, string FromAddress, string? FromName, string To, string Cc, string Subject, string Text,
    IReadOnlyList<MailAttachment> Attachments, string? References, bool AutoSubmitted = false, bool Bulk = false)
{
    public string From => FromName is { Length: > 0 } name ? $"{name} <{FromAddress}>" : FromAddress;
}

/// <summary>A mail to send: to whom, the subject, the text, the mail it answers (its Message-ID and references) and the files that go with it.</summary>
public sealed record MailDraft(IReadOnlyList<string> To, IReadOnlyList<string> Cc, string Subject, string Body, string? InReplyTo = null, string? References = null)
{
    public IReadOnlyList<MailFile> Files { get; init; } = [];
}

/// <summary>What a look at a folder found: the new mails (oldest first) and where the next look starts (<c>uidvalidity:uid</c>).</summary>
public sealed record MailPoll(string Cursor, IReadOnlyList<MailMessage> Messages);

/// <summary>A mailbox over IMAP and SMTP (MailKit; a fake in the tests).</summary>
public interface IMailboxClient
{
    Task<IReadOnlyList<string>> FoldersAsync(MailboxAccount account, TimeSpan timeout, CancellationToken ct);

    /// <summary>The newest mails of a folder (newest first); only unread ones, or those whose subject, sender or text contains <paramref name="search"/>.</summary>
    Task<IReadOnlyList<MailSummary>> ListAsync(MailboxAccount account, string folder, bool unreadOnly, string? search, int count, TimeSpan timeout, CancellationToken ct);

    /// <summary>One mail (it is not marked as read); null when there is none with that UID.</summary>
    Task<MailMessage?> ReadAsync(MailboxAccount account, string folder, uint uid, TimeSpan timeout, CancellationToken ct);

    /// <summary>The attachments of one mail with their bytes; null when there is none with that UID.</summary>
    Task<MailAttachments?> AttachmentsAsync(MailboxAccount account, string folder, uint uid, TimeSpan timeout, CancellationToken ct);

    Task SendAsync(MailboxAccount account, MailDraft mail, TimeSpan timeout, CancellationToken ct);

    /// <summary>Moves a mail into another folder; false when it is not there.</summary>
    Task<bool> MoveAsync(MailboxAccount account, string folder, uint uid, string target, TimeSpan timeout, CancellationToken ct);

    /// <summary>
    /// The mails that came since <paramref name="cursor"/> (at most <paramref name="max"/>, oldest first). Without a cursor, or after the server renumbered the
    /// folder, it starts now: the mails that are there already never count as new.
    /// </summary>
    Task<MailPoll> PollAsync(MailboxAccount account, string folder, string? cursor, int max, TimeSpan timeout, CancellationToken ct);

    /// <summary>Signs in to IMAP and SMTP and says what it found.</summary>
    Task<string> TestAsync(MailboxAccount account, TimeSpan timeout, CancellationToken ct);
}

public sealed class MailboxClient : IMailboxClient
{
    /// <summary>The longest text of a mail that is kept (the start, for the model).</summary>
    public const int MaxText = 16_000;

    public async Task<IReadOnlyList<string>> FoldersAsync(MailboxAccount account, TimeSpan timeout, CancellationToken ct)
    {
        using var imap = await ImapAsync(account, timeout, ct);
        var root = imap.GetFolder(imap.PersonalNamespaces[0]);
        var all = await root.GetSubfoldersAsync(true, ct);
        var names = new List<string> { "INBOX" };
        names.AddRange(all.Where(f => !f.Attributes.HasFlag(FolderAttributes.NonExistent) && !f.Attributes.HasFlag(FolderAttributes.NoSelect))
            .Select(f => f.FullName).Where(n => !n.Equals("INBOX", StringComparison.OrdinalIgnoreCase)).OrderBy(n => n, StringComparer.OrdinalIgnoreCase));
        await imap.DisconnectAsync(true, ct);
        return names;
    }

    public async Task<IReadOnlyList<MailSummary>> ListAsync(MailboxAccount account, string folder, bool unreadOnly, string? search, int count, TimeSpan timeout, CancellationToken ct)
    {
        using var imap = await ImapAsync(account, timeout, ct);
        var box = await OpenAsync(imap, folder, FolderAccess.ReadOnly, ct);
        SearchQuery query = unreadOnly ? SearchQuery.NotSeen : SearchQuery.All;
        if (!string.IsNullOrWhiteSpace(search))
        {
            var words = search.Trim();
            query = query.And(SearchQuery.SubjectContains(words).Or(SearchQuery.FromContains(words)).Or(SearchQuery.BodyContains(words)));
        }

        var uids = await box.SearchAsync(query, ct);
        var newest = uids.OrderByDescending(u => u.Id).Take(Math.Clamp(count, 1, 50)).ToList();
        if (newest.Count == 0)
        {
            await imap.DisconnectAsync(true, ct);
            return [];
        }

        var items = await box.FetchAsync(newest, MessageSummaryItems.UniqueId | MessageSummaryItems.Envelope | MessageSummaryItems.Flags | MessageSummaryItems.BodyStructure, ct);
        var result = items.OrderByDescending(i => i.UniqueId.Id).Select(i => new MailSummary(
            i.UniqueId.Id,
            i.Envelope?.Date ?? DateTimeOffset.MinValue,
            i.Envelope?.From?.ToString() ?? string.Empty,
            i.Envelope?.To?.ToString() ?? string.Empty,
            i.Envelope?.Subject ?? string.Empty,
            i.Flags?.HasFlag(MessageFlags.Seen) == true,
            i.Attachments?.Any() == true)).ToList();
        await imap.DisconnectAsync(true, ct);
        return result;
    }

    public async Task<MailMessage?> ReadAsync(MailboxAccount account, string folder, uint uid, TimeSpan timeout, CancellationToken ct)
        => await MessageAsync(account, folder, uid, timeout, ct) is var (message, name) ? Of(message, name, uid) : null;

    public async Task<MailAttachments?> AttachmentsAsync(MailboxAccount account, string folder, uint uid, TimeSpan timeout, CancellationToken ct)
        => await MessageAsync(account, folder, uid, timeout, ct) is var (message, name)
            ? new MailAttachments(IdOf(message, name, uid), Parts(message).Select(p => new MailAttachmentContent(p.Info, Content(p.Entity))).ToList())
            : null;

    private static async Task<(MimeMessage Message, string Folder)?> MessageAsync(MailboxAccount account, string folder, uint uid, TimeSpan timeout, CancellationToken ct)
    {
        if (uid == 0)
        {
            return null;
        }

        using var imap = await ImapAsync(account, timeout, ct);
        var box = await OpenAsync(imap, folder, FolderAccess.ReadOnly, ct);
        var found = await box.SearchAsync(SearchQuery.Uids([new UniqueId(box.UidValidity, uid)]), ct);
        if (found.Count == 0)
        {
            await imap.DisconnectAsync(true, ct);
            return null;
        }

        var message = await box.GetMessageAsync(found[0], ct);
        await imap.DisconnectAsync(true, ct);
        return (message, box.FullName);
    }

    public async Task SendAsync(MailboxAccount account, MailDraft mail, TimeSpan timeout, CancellationToken ct)
    {
        using var message = Compose(account, mail);
        using var smtp = new SmtpClient { Timeout = (int)timeout.TotalMilliseconds };
        await smtp.ConnectAsync(account.SmtpHost, account.SmtpPort, Options(account.SmtpSecurity), ct);
        await smtp.AuthenticateAsync(account.Username, account.Password, ct);
        await smtp.SendAsync(message, ct);
        await smtp.DisconnectAsync(true, ct);
    }

    /// <summary>The mail as it goes out: plain text, and the files as attachments after it.</summary>
    public static MimeMessage Compose(MailboxAccount account, MailDraft mail)
    {
        var message = new MimeMessage();
        message.From.Add(new MailboxAddress(account.DisplayName ?? string.Empty, account.Address));
        message.To.AddRange(mail.To.Select(MailboxAddress.Parse));
        message.Cc.AddRange(mail.Cc.Select(MailboxAddress.Parse));
        message.Subject = mail.Subject;
        if (mail.InReplyTo is { Length: > 0 } inReplyTo)
        {
            message.InReplyTo = inReplyTo.Trim('<', '>');
            foreach (var reference in (mail.References ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries).Append(inReplyTo))
            {
                message.References.Add(reference.Trim('<', '>'));
            }
        }

        var text = new TextPart("plain") { Text = mail.Body };
        if (mail.Files.Count == 0)
        {
            message.Body = text;
            return message;
        }

        var parts = new Multipart("mixed") { text };
        foreach (var file in mail.Files)
        {
            // A mail inside a mail may not be base64: it goes as a plain file.
            var type = file.MediaType == "message/rfc822" ? "application/octet-stream" : file.MediaType;
            parts.Add(new MimePart(ContentType.Parse(type))
            {
                Content = new MimeContent(file.Content),
                ContentDisposition = new ContentDisposition(ContentDisposition.Attachment),
                ContentTransferEncoding = ContentEncoding.Base64,
                FileName = file.Name,
            });
        }

        message.Body = parts;
        return message;
    }

    public async Task<bool> MoveAsync(MailboxAccount account, string folder, uint uid, string target, TimeSpan timeout, CancellationToken ct)
    {
        if (uid == 0)
        {
            return false;
        }

        using var imap = await ImapAsync(account, timeout, ct);
        var box = await OpenAsync(imap, folder, FolderAccess.ReadWrite, ct);
        var destination = await imap.GetFolderAsync(target, ct);
        var found = await box.SearchAsync(SearchQuery.Uids([new UniqueId(box.UidValidity, uid)]), ct);
        if (found.Count == 0)
        {
            await imap.DisconnectAsync(true, ct);
            return false;
        }

        await box.MoveToAsync(found[0], destination, ct);
        await imap.DisconnectAsync(true, ct);
        return true;
    }

    public async Task<MailPoll> PollAsync(MailboxAccount account, string folder, string? cursor, int max, TimeSpan timeout, CancellationToken ct)
    {
        using var imap = await ImapAsync(account, timeout, ct);
        var box = await OpenAsync(imap, folder, FolderAccess.ReadOnly, ct);
        var validity = box.UidValidity;
        var (knownValidity, last) = ParseCursor(cursor);
        if (knownValidity != validity)
        {
            // The first look (or the server renumbered the folder): what is there now is not new.
            var top = box.UidNext is { } next && next.Id > 0 ? next.Id - 1 : (await box.SearchAsync(SearchQuery.All, ct)).Select(u => u.Id).DefaultIfEmpty(0u).Max();
            await imap.DisconnectAsync(true, ct);
            return new MailPoll($"{validity}:{top}", []);
        }

        var newer = (await box.SearchAsync(SearchQuery.Uids(new UniqueIdRange(new UniqueId(validity, last + 1), UniqueId.MaxValue)), ct))
            .Where(u => u.Id > last).OrderBy(u => u.Id).Take(Math.Max(1, max)).ToList();
        var messages = new List<MailMessage>();
        foreach (var uid in newer)
        {
            messages.Add(Of(await box.GetMessageAsync(uid, ct), box.FullName, uid.Id));
        }

        await imap.DisconnectAsync(true, ct);
        return new MailPoll($"{validity}:{(newer.Count > 0 ? newer[^1].Id : last)}", messages);
    }

    public async Task<string> TestAsync(MailboxAccount account, TimeSpan timeout, CancellationToken ct)
    {
        string found;
        using (var imap = await ImapAsync(account, timeout, ct))
        {
            var inbox = imap.Inbox;
            await inbox.OpenAsync(FolderAccess.ReadOnly, ct);
            var unread = (await inbox.SearchAsync(SearchQuery.NotSeen, ct)).Count;
            found = $"IMAP: signed in, the inbox has {inbox.Count:N0} mails ({unread:N0} unread).";
            await imap.DisconnectAsync(true, ct);
        }

        using var smtp = new SmtpClient { Timeout = (int)timeout.TotalMilliseconds };
        await smtp.ConnectAsync(account.SmtpHost, account.SmtpPort, Options(account.SmtpSecurity), ct);
        await smtp.AuthenticateAsync(account.Username, account.Password, ct);
        await smtp.DisconnectAsync(true, ct);
        return found + " SMTP: signed in.";
    }

    /// <summary>The cursor's parts (<c>uidvalidity:uid</c>); zeros for none.</summary>
    public static (uint Validity, uint Uid) ParseCursor(string? cursor)
    {
        var parts = (cursor ?? string.Empty).Split(':');
        return parts.Length == 2 && uint.TryParse(parts[0], out var v) && uint.TryParse(parts[1], out var u) ? (v, u) : (0, 0);
    }

    /// <summary>
    /// What is attached to a mail, numbered from 1: the parts named as attachments, and whatever else is not its text (photos an iPhone puts into the text, a forwarded
    /// mail, an invitation). Signatures and keys of a signed mail are none.
    /// </summary>
    public static IReadOnlyList<(MailAttachment Info, MimeEntity Entity)> Parts(MimeMessage message)
    {
        var result = new List<(MailAttachment, MimeEntity)>();
        foreach (var part in message.BodyParts)
        {
            var type = part.ContentType.MimeType.ToLowerInvariant();
            if (type is "application/pgp-signature" or "application/pgp-encrypted" or "application/pkcs7-signature" or "application/x-pkcs7-signature"
                || (part is TextPart && !part.IsAttachment && type != "text/calendar" && string.IsNullOrEmpty(part.ContentDisposition?.FileName ?? part.ContentType.Name)))
            {
                continue;
            }

            var number = result.Count + 1;
            var name = part.ContentDisposition?.FileName ?? part.ContentType.Name;
            if (string.IsNullOrWhiteSpace(name))
            {
                name = part is MessagePart forwarded ? (forwarded.Message?.Subject is { Length: > 0 } subject ? subject : "mail") + ".eml"
                    : $"attachment-{number}" + (type == "text/calendar" ? ".ics" : MimeTypes.TryGetExtension(type, out var extension) ? extension : string.Empty);
            }

            using var size = new MeasuringStream();
            if (part is MessagePart inner)
            {
                inner.Message?.WriteTo(size);
            }
            else
            {
                (part as MimePart)?.Content?.DecodeTo(size);
            }

            result.Add((new MailAttachment(number, FileTypes.CleanName(name), type, size.Length, !part.IsAttachment), part));
        }

        return result;
    }

    /// <summary>The bytes of an attachment, decoded.</summary>
    private static Stream Content(MimeEntity part)
    {
        if (part is MimePart { Content: { } content })
        {
            return content.Open();
        }

        var stream = new MemoryStream();
        (part as MessagePart)?.Message?.WriteTo(stream);
        stream.Position = 0;
        return stream;
    }

    private static string IdOf(MimeMessage message, string folder, uint uid) => message.MessageId ?? $"{folder}:{uid}";

    /// <summary>A MimeKit message as the tools give it: the plain text (or the HTML as text), cut, and what is attached.</summary>
    public static MailMessage Of(MimeMessage message, string folder, uint uid)
    {
        var from = message.From.Mailboxes.FirstOrDefault();
        var text = message.TextBody is { Length: > 0 } plain ? plain : message.HtmlBody is { Length: > 0 } html ? HtmlText.ToText(html) : string.Empty;
        text = text.Replace("\r\n", "\n", StringComparison.Ordinal).Trim();
        if (text.Length > MaxText)
        {
            text = text[..MaxText] + "\n[cut]";
        }

        return new MailMessage(
            uid,
            folder,
            IdOf(message, folder, uid),
            message.Date,
            from?.Address ?? string.Empty,
            from?.Name,
            message.To.ToString(),
            message.Cc.ToString(),
            message.Subject ?? string.Empty,
            text,
            Parts(message).Select(p => p.Info).ToList(),
            message.References.Count > 0 ? string.Join(' ', message.References.Select(r => "<" + r + ">")) : null,
            AutoSubmitted: (message.Headers["Auto-Submitted"] is { Length: > 0 } auto && !auto.Trim().Equals("no", StringComparison.OrdinalIgnoreCase))
                           || message.Headers.Contains("X-Autoreply") || message.Headers.Contains("X-Autorespond")
                           || (from?.Address ?? string.Empty).StartsWith("mailer-daemon@", StringComparison.OrdinalIgnoreCase),
            Bulk: message.Headers.Contains("List-Id") || message.Headers.Contains("List-Unsubscribe")
                  || (message.Headers["Precedence"] ?? string.Empty).Trim().ToLowerInvariant() is "bulk" or "list" or "junk");
    }

    private static async Task<ImapClient> ImapAsync(MailboxAccount account, TimeSpan timeout, CancellationToken ct)
    {
        var imap = new ImapClient { Timeout = (int)timeout.TotalMilliseconds };
        try
        {
            await imap.ConnectAsync(account.ImapHost, account.ImapPort, Options(account.ImapSecurity), ct);
            await imap.AuthenticateAsync(account.Username, account.Password, ct);
            return imap;
        }
        catch
        {
            imap.Dispose();
            throw;
        }
    }

    private static async Task<IMailFolder> OpenAsync(ImapClient imap, string folder, FolderAccess access, CancellationToken ct)
    {
        var box = string.IsNullOrWhiteSpace(folder) || folder.Equals("INBOX", StringComparison.OrdinalIgnoreCase) ? imap.Inbox : await imap.GetFolderAsync(folder.Trim(), ct);
        await box.OpenAsync(access, ct);
        return box;
    }

    private static SecureSocketOptions Options(MailboxSecurity security) => security switch
    {
        MailboxSecurity.StartTls => SecureSocketOptions.StartTls,
        MailboxSecurity.None => SecureSocketOptions.None,
        _ => SecureSocketOptions.SslOnConnect,
    };
}
