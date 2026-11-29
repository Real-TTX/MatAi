using MatAi.Core.Entities;

namespace MatAi.Core.Automations;

/// <summary>
/// Ready-made starts: the weekly security audit of the servers an agent may reach (the owner's first wish for automations) and the read-only commands such an
/// audit needs on the agent's list, so it runs unattended without stopping at every look.
/// </summary>
public static class AutomationTemplates
{
    public const string AuditName = "weekly-security-audit";

    public const string AuditTask =
        "Run a security audit of every server you can reach, with read-only commands only; change nothing.\n"
        + "For each server check: pending (security) updates; listening ports and the processes behind them; the SSH settings (root login, password "
        + "authentication); failed logins and sudo use of the last 7 days; the users with a login shell; set-uid files and world-writable files in /etc; disk "
        + "space; the running containers and their images; the firewall rules.\n"
        + "Report per server: what is fine, what needs attention (with the command that showed it) and what you recommend, the most urgent first.";

    /// <summary>The audit on Mondays at 06:00.</summary>
    public static AutomationInput Audit(long agentId, string timeZone) => new(
        AuditName, agentId, AuditTask, true, AutomationTrigger.Weekly, null, 6 * 60, DayOfWeek.Monday, timeZone, false, 150_000);

    /// <summary>
    /// The commands an audit reads with: exact lines where the program could change something with other arguments (the rules let a changing program run only
    /// when a line names it exactly), patterns where it only reads.
    /// </summary>
    public static readonly IReadOnlyList<string> AuditCommands =
    [
        "uptime", "hostname", "uname -a", "cat /etc/os-release", "whoami", "id", "w", "who",
        "df -h", "df -i", "free -m",
        "ss -tlnp", "ss -tulpn", "ss -tln", "netstat -tlnp",
        "ps aux", "ps -eo *",
        "systemctl list-units *", "systemctl list-timers *", "systemctl status *", "systemctl is-enabled *", "systemctl is-active *",
        "journalctl *", "last *", "lastlog", "lastb *",
        "cat /etc/ssh/sshd_config", "sshd -T", "cat /etc/passwd", "cat /etc/group", "getent *",
        "apt list --upgradable", "apt-get -s upgrade", "dnf check-update", "yum check-update", "apk version -l '<'",
        "docker ps*", "docker images*", "docker inspect *", "docker version", "docker info",
        "ufw status*", "iptables -L -n", "iptables -S", "nft list ruleset",
        "find / -xdev -perm -4000 -type f", "find /etc -xdev -type f -perm -o+w",
        "grep *", "sort", "sort *", "uniq", "uniq -c", "head", "head *", "tail", "tail *", "wc", "wc *", "cut *", "ls", "ls *", "stat *",
    ];
}
