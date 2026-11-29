using MatAi.Core.Automations;
using MatAi.Core.Configuration;
using MatAi.Core.Entities;
using MatAi.Core.Mail;

namespace MatAi.Tests;

/// <summary>The mail of an automation's run (<see cref="AutomationReport"/>), the addresses a person enters (<see cref="MailAddresses"/>) and the public address of the links.</summary>
public sealed class ReportMailTests
{
    private static readonly Automation Audit = new() { Name = "weekly-security-audit", TimeZone = "Europe/Berlin", MailWhen = AutomationMail.EveryRun, MailTo = "ops@example.test" };

    private static AutomationRun Run(AutomationRunStatus status, string? result = null, string? error = null) => new()
    {
        Id = 12,
        AutomationName = Audit.Name,
        Status = status,
        StartedUtc = new DateTime(2026, 11, 30, 5, 0, 0, DateTimeKind.Utc),
        EndedUtc = status == AutomationRunStatus.Waiting ? null : new DateTime(2026, 11, 30, 5, 4, 0, DateTimeKind.Utc),
        Tokens = 41_233,
        Result = result,
        Error = error,
    };

    [Theory]
    [InlineData(AutomationMail.EveryRun, AutomationRunStatus.Done, true)]
    [InlineData(AutomationMail.EveryRun, AutomationRunStatus.Waiting, true)]
    [InlineData(AutomationMail.EveryRun, AutomationRunStatus.Failed, true)]
    [InlineData(AutomationMail.EveryRun, AutomationRunStatus.Stopped, false)]
    [InlineData(AutomationMail.EveryRun, AutomationRunStatus.Running, false)]
    [InlineData(AutomationMail.Problems, AutomationRunStatus.Done, false)]
    [InlineData(AutomationMail.Problems, AutomationRunStatus.Waiting, true)]
    [InlineData(AutomationMail.Problems, AutomationRunStatus.OverBudget, true)]
    [InlineData(AutomationMail.Problems, AutomationRunStatus.OutOfSteps, true)]
    [InlineData(AutomationMail.Off, AutomationRunStatus.Failed, false)]
    public void A_mail_is_due_when_the_automation_says_so(AutomationMail when, AutomationRunStatus status, bool due)
        => Assert.Equal(due, AutomationReport.IsDue(when, status));

    [Fact]
    public void The_report_says_the_state_the_times_in_the_zone_the_report_and_the_link()
    {
        var mail = AutomationReport.Compose("MatAi", Audit, Run(AutomationRunStatus.Done, "## web-1\n- 3 security updates pending"), 18, null, "https://ai.example.com/Automations/Run?id=12", ["ops@example.test"]);

        Assert.Equal("[MatAi] weekly-security-audit: the report of run 12", mail.Subject);
        Assert.Equal(["ops@example.test"], mail.To);
        Assert.StartsWith("weekly-security-audit, run 12: Done\nStarted 2026-11-30 06:00, ended 06:04 (Europe/Berlin); 41,233 tokens, 18 tool calls.\n", mail.Text, StringComparison.Ordinal);
        Assert.Contains("Report\n------\n\n## web-1\n- 3 security updates pending\n", mail.Text, StringComparison.Ordinal);
        Assert.Contains("The run: https://ai.example.com/Automations/Run?id=12", mail.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void A_run_that_waits_names_the_call_and_one_that_failed_says_why_without_a_link_it_says_where()
    {
        var call = new ToolRun { AgentName = "ops", Tool = "ssh_exec", CredentialName = "web-1", Input = "systemctl restart nginx", Reason = "systemctl restart changes something." };
        var waiting = AutomationReport.Compose("MatAi", Audit, Run(AutomationRunStatus.Waiting, "I will restart nginx."), 3, call, null, ["ops@example.test"]);

        Assert.Equal("[MatAi] weekly-security-audit: run 12 waits for your approval", waiting.Subject);
        Assert.Contains("ops wants to use ssh_exec on web-1:\n\n    systemctl restart nginx\n\nsystemctl restart changes something.\n", waiting.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("I will restart nginx.", waiting.Text, StringComparison.Ordinal);
        Assert.Contains("In MatAi: Agents, Automations, Runs, run 12.", waiting.Text, StringComparison.Ordinal);

        var failed = AutomationReport.Compose("MatAi", Audit, Run(AutomationRunStatus.OverBudget, "Half done.", "It used its budget of 150,000 tokens."), 40, null, null, ["ops@example.test"]);
        Assert.Equal("[MatAi] weekly-security-audit: run 12 ran out of tokens", failed.Subject);
        Assert.Contains("\nIt used its budget of 150,000 tokens.\n", failed.Text, StringComparison.Ordinal);
        Assert.Contains("The last answer\n---------------\n\nHalf done.", failed.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void Addresses_are_split_checked_and_written_back_in_one_form()
    {
        var (list, error) = MailAddresses.Parse(" ops@example.test;dev@example.test\nOPS@example.test ");
        Assert.Null(error);
        Assert.Equal(["ops@example.test", "dev@example.test"], list);
        Assert.Equal("ops@example.test, dev@example.test", MailAddresses.Join(list));

        Assert.Equal("Enter at least one mail address.", MailAddresses.Parse("  ").Error);
        Assert.Equal("\"nope\" is not a mail address.", MailAddresses.Parse("ops@example.test nope").Error);
        Assert.False(MailAddresses.IsAddress("Ops <ops@example.test>"));
        Assert.False(MailAddresses.IsAddress("@example.test"));
        Assert.Empty(MailAddresses.Split(null));
    }

    [Fact]
    public void The_link_uses_the_setting_first_then_the_address_matos_gives()
    {
        var given = PublicAddress.From("https://ai.example.com/");
        Assert.Equal("https://ai.example.com", given.Url);
        Assert.Equal("https://ai.example.com", given.Base(new SystemConfig()));
        Assert.Equal("https://matai.example.org", given.Base(new SystemConfig { PublicUrl = "https://matai.example.org/" }));
        Assert.Null(PublicAddress.From("ftp://x").Url);
        Assert.Null(PublicAddress.From(null).Base(new SystemConfig()));
    }

    [Fact]
    public void The_sender_says_where_the_mail_goes_without_the_password()
    {
        var sender = new SmtpMailSender(new MailServer("matsmtp", 2025, "matai", "secret-pw", "matai@example.com", MailSecurity.StartTls), Microsoft.Extensions.Logging.Abstractions.NullLogger<SmtpMailSender>.Instance);
        Assert.True(sender.IsConfigured);
        Assert.Equal("Through MatSMTP (matsmtp:2025, STARTTLS) as matai@example.com.", sender.Describe());

        var none = new SmtpMailSender(null, Microsoft.Extensions.Logging.Abstractions.NullLogger<SmtpMailSender>.Instance);
        Assert.False(none.IsConfigured);
        Assert.Null(none.Describe());
    }
}
