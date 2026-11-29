using System.Net.Mail;
using MailKit.Security;
using Microsoft.Extensions.Logging;
using MimeKit;

namespace MatAi.Core.Mail;

/// <summary>How the connection to the mail server is secured.</summary>
public enum MailSecurity
{
    None,
    StartTls,
    Tls,
}

/// <summary>
/// Where MatAi's mail goes: MatSMTP, the relay of the family, with the relay user MatOS made for MatAi (the binding <c>mail.smtp</c>, the variables
/// <c>MATSMTP_*</c>; the host reads them). <see cref="From"/> is the sender MatSMTP allows (<c>matai@&lt;domain&gt;</c>).
/// </summary>
public sealed record MailServer(string Host, int Port, string? Username, string? Password, string From, MailSecurity Security);

/// <summary>One mail: plain text (a report is Markdown, which reads well as it is).</summary>
public sealed record OutgoingMail(IReadOnlyList<string> To, string Subject, string Text);

/// <summary>Sends MatAi's mail. Without a <see cref="MailServer"/> nothing can be sent (<see cref="IsConfigured"/> is false).</summary>
public interface IMailSender
{
    bool IsConfigured { get; }

    /// <summary>Where the mail goes, for a person (never the password); null without a server.</summary>
    string? Describe();

    /// <summary>Sends the mail; throws when the server refuses it or cannot be reached.</summary>
    Task SendAsync(OutgoingMail mail, CancellationToken ct = default);
}

/// <summary>The mail through SMTP (MailKit), one connection per mail, 15 seconds at most per step.</summary>
public sealed class SmtpMailSender : IMailSender
{
    private readonly MailServer? _server;
    private readonly ILogger<SmtpMailSender> _logger;

    public SmtpMailSender(MailServer? server, ILogger<SmtpMailSender> logger)
    {
        _server = server;
        _logger = logger;
    }

    public bool IsConfigured => _server is not null;

    public string? Describe() => _server is null ? null : MailAddresses.Describe(_server);

    public async Task SendAsync(OutgoingMail mail, CancellationToken ct = default)
    {
        var server = _server ?? throw new InvalidOperationException("Mail is not set up: MatSMTP is not connected.");
        var message = new MimeMessage();
        message.From.Add(new MailboxAddress("MatAi", server.From));
        foreach (var to in mail.To)
        {
            message.To.Add(MailboxAddress.Parse(to));
        }

        message.Subject = mail.Subject;
        message.Body = new TextPart("plain") { Text = mail.Text };

        using var client = new MailKit.Net.Smtp.SmtpClient { Timeout = 15_000 };
        var security = server.Security switch
        {
            MailSecurity.Tls => SecureSocketOptions.SslOnConnect,
            MailSecurity.StartTls => SecureSocketOptions.StartTls,
            _ => SecureSocketOptions.None,
        };
        await client.ConnectAsync(server.Host, server.Port, security, ct);
        if (server.Username is { } user)
        {
            await client.AuthenticateAsync(user, server.Password ?? string.Empty, ct);
        }

        await client.SendAsync(message, ct);
        await client.DisconnectAsync(true, ct);
        _logger.LogInformation("Mail \"{Subject}\" sent to {Count} address(es)", mail.Subject, mail.To.Count);
    }
}

/// <summary>The addresses a person enters (separated by commas, semicolons, spaces or lines), checked and written back in one form.</summary>
public static class MailAddresses
{
    public const int Max = 10;

    /// <summary>The addresses, or an error for the form.</summary>
    public static (IReadOnlyList<string> Addresses, string? Error) Parse(string? text)
    {
        var parts = (text ?? string.Empty).Split([',', ';', ' ', '\n', '\r', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var list = new List<string>();
        foreach (var part in parts)
        {
            if (!IsAddress(part))
            {
                return ([], $"\"{(part.Length <= 60 ? part : part[..60] + "…")}\" is not a mail address.");
            }

            if (!list.Contains(part, StringComparer.OrdinalIgnoreCase))
            {
                list.Add(part);
            }
        }

        return list.Count switch
        {
            0 => ([], "Enter at least one mail address."),
            > Max => ([], $"At most {Max} addresses."),
            _ => (list, null),
        };
    }

    /// <summary>A plain address (<c>name@example.com</c>), no display name, nothing around it.</summary>
    public static bool IsAddress(string value)
        => value.Length <= 254 && value.IndexOf('@') > 0 && MailAddress.TryCreate(value, out var parsed) && parsed.Address == value && string.IsNullOrEmpty(parsed.DisplayName);

    public static string Join(IEnumerable<string> addresses) => string.Join(", ", addresses);

    public static IReadOnlyList<string> Split(string? stored) => Parse(stored).Addresses;

    public static string Describe(MailServer server)
    {
        var security = server.Security switch
        {
            MailSecurity.StartTls => ", STARTTLS",
            MailSecurity.Tls => ", TLS",
            _ => string.Empty,
        };
        return $"Through MatSMTP ({server.Host}:{server.Port}{security}) as {server.From}.";
    }
}
