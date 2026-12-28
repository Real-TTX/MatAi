using MatAi.Core.Entities;
using Microsoft.EntityFrameworkCore;

namespace MatAi.Core.Data;

/// <summary>
/// EF Core context for the SQLite logic database. Enforces the project conventions centrally: PascalCase singular table names, a BIGINT <c>Id</c> primary key,
/// audit columns that are filled automatically, and soft delete (a <c>Remove</c> becomes an <see cref="UpdateState.Deleted"/> update and deleted rows are hidden by a
/// global query filter). What is content (prompt logs, transcripts, conversations), what only counts (usage), sessions and the parts of a model or a client
/// (routes, pair limits) are really deleted instead: privacy means it is gone, and a part is saved again as a whole.
/// </summary>
public class MatAiDbContext : DbContext
{
    private readonly ICurrentUserAccessor _currentUser;

    public MatAiDbContext(DbContextOptions<MatAiDbContext> options, ICurrentUserAccessor currentUser)
        : base(options)
    {
        _currentUser = currentUser;
    }

    public DbSet<User> Users => Set<User>();
    public DbSet<UserSession> UserSessions => Set<UserSession>();
    public DbSet<ActivityEntry> Activity => Set<ActivityEntry>();
    public DbSet<Profile> Profiles => Set<Profile>();
    public DbSet<VirtualModel> VirtualModels => Set<VirtualModel>();
    public DbSet<ModelRoute> ModelRoutes => Set<ModelRoute>();
    public DbSet<Client> Clients => Set<Client>();
    public DbSet<ClientModelLimit> ClientModelLimits => Set<ClientModelLimit>();
    public DbSet<RoutingPolicy> RoutingPolicies => Set<RoutingPolicy>();
    public DbSet<UsageRecord> Usage => Set<UsageRecord>();
    public DbSet<PromptLog> PromptLogs => Set<PromptLog>();
    public DbSet<Price> Prices => Set<Price>();
    public DbSet<Conversation> Conversations => Set<Conversation>();
    public DbSet<ChatMessage> ChatMessages => Set<ChatMessage>();
    public DbSet<ChatFile> ChatFiles => Set<ChatFile>();
    public DbSet<Assistant> Assistants => Set<Assistant>();
    public DbSet<AssistantTranscript> AssistantTranscripts => Set<AssistantTranscript>();
    public DbSet<Credential> Credentials => Set<Credential>();
    public DbSet<Agent> Agents => Set<Agent>();
    public DbSet<AgentCredential> AgentCredentials => Set<AgentCredential>();
    public DbSet<ToolRun> ToolRuns => Set<ToolRun>();
    public DbSet<Automation> Automations => Set<Automation>();
    public DbSet<AutomationRun> AutomationRuns => Set<AutomationRun>();
    public DbSet<ConnectorEvent> ConnectorEvents => Set<ConnectorEvent>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        modelBuilder.Entity<User>(e =>
        {
            e.ToTable("User");
            e.Property(x => x.Username).HasMaxLength(128).IsRequired();
            e.Property(x => x.DisplayName).HasMaxLength(256).IsRequired();
            e.Property(x => x.Email).HasMaxLength(256);
            e.Property(x => x.PasswordHash).HasMaxLength(512);
            e.Property(x => x.Theme).HasMaxLength(16).IsRequired();
            e.Property(x => x.TotpSecret).HasMaxLength(1000);
            e.Property(x => x.ExternalSubject).HasMaxLength(256);
            e.Property(x => x.Role).HasConversion<int>();
            // Unique only among non-deleted rows, so a user name can be used again after a soft delete.
            e.HasIndex(x => x.Username).IsUnique().HasFilter("\"UpdateState\" <> 0");
            e.HasIndex(x => x.ExternalSubject);
            e.HasQueryFilter(x => x.UpdateState != UpdateState.Deleted);
        });

        modelBuilder.Entity<UserSession>(e =>
        {
            e.ToTable("UserSession");
            e.Property(x => x.Token).HasMaxLength(64).IsRequired();
            e.Property(x => x.UserAgent).HasMaxLength(512);
            e.Property(x => x.IpAddress).HasMaxLength(64);
            e.Property(x => x.IdToken).HasMaxLength(8000);
            e.Property(x => x.IdentitySessionId).HasMaxLength(256);
            e.HasIndex(x => x.Token).IsUnique();
            e.HasIndex(x => x.UserId);
            e.HasIndex(x => x.IdentitySessionId);
            e.HasOne(x => x.User).WithMany(u => u.Sessions).HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
            e.HasQueryFilter(x => x.UpdateState != UpdateState.Deleted);
        });

        modelBuilder.Entity<ActivityEntry>(e =>
        {
            e.ToTable("ActivityEntry");
            e.Property(x => x.Kind).HasConversion<int>();
            e.Property(x => x.Username).HasMaxLength(128);
            e.Property(x => x.Detail).HasMaxLength(500);
            e.Property(x => x.IpAddress).HasMaxLength(64);
            e.HasIndex(x => x.CreateDate);
            e.HasQueryFilter(x => x.UpdateState != UpdateState.Deleted);
        });

        modelBuilder.Entity<Profile>(e =>
        {
            e.ToTable("Profile");
            e.Property(x => x.Name).HasMaxLength(100).IsRequired();
            e.Property(x => x.Kind).HasConversion<int>();
            e.Property(x => x.BaseUrl).HasMaxLength(500);
            e.Property(x => x.ApiKeyProtected).HasMaxLength(4000);
            e.Property(x => x.ApiVersion).HasMaxLength(40);
            e.Property(x => x.Organization).HasMaxLength(100);
            e.Property(x => x.LastError).HasMaxLength(500);
            e.HasIndex(x => x.Name).IsUnique().HasFilter("\"UpdateState\" <> 0");
            e.HasQueryFilter(x => x.UpdateState != UpdateState.Deleted);
        });

        modelBuilder.Entity<VirtualModel>(e =>
        {
            e.ToTable("VirtualModel");
            e.Property(x => x.Name).HasMaxLength(64).IsRequired();
            e.Property(x => x.Description).HasMaxLength(500);
            e.Property(x => x.BaseInstructions).HasMaxLength(20000);
            e.Property(x => x.Kind).HasConversion<int>();
            e.Property(x => x.ChatAccess).HasConversion<int>();
            e.HasIndex(x => x.Name).IsUnique().HasFilter("\"UpdateState\" <> 0");
            e.HasQueryFilter(x => x.UpdateState != UpdateState.Deleted);
        });

        modelBuilder.Entity<ModelRoute>(e =>
        {
            e.ToTable("ModelRoute");
            e.Property(x => x.Model).HasMaxLength(200).IsRequired();
            e.HasIndex(x => x.VirtualModelId);
            e.HasOne(x => x.VirtualModel).WithMany(m => m.Routes).HasForeignKey(x => x.VirtualModelId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.Profile).WithMany().HasForeignKey(x => x.ProfileId).OnDelete(DeleteBehavior.Restrict);
            e.HasQueryFilter(x => x.UpdateState != UpdateState.Deleted);
        });

        modelBuilder.Entity<Client>(e =>
        {
            e.ToTable("Client");
            e.Property(x => x.ApiId).HasMaxLength(64).IsRequired();
            e.Property(x => x.DisplayName).HasMaxLength(200).IsRequired();
            e.Property(x => x.ManagedBy).HasMaxLength(64);
            e.Property(x => x.KeyHash).HasMaxLength(128).IsRequired();
            e.Property(x => x.KeyHint).HasMaxLength(32).IsRequired();
            e.Property(x => x.AllowedModels).HasMaxLength(4000);
            e.Property(x => x.Instructions).HasMaxLength(20000);
            e.Property(x => x.Tags).HasMaxLength(1000);
            e.HasIndex(x => x.ApiId).IsUnique().HasFilter("\"UpdateState\" <> 0");
            e.HasIndex(x => x.KeyHash);
            e.HasQueryFilter(x => x.UpdateState != UpdateState.Deleted);
        });

        modelBuilder.Entity<RoutingPolicy>(e =>
        {
            e.ToTable("RoutingPolicy");
            e.Property(x => x.Name).HasMaxLength(100).IsRequired();
            e.Property(x => x.ClientApiId).HasMaxLength(64);
            e.Property(x => x.Tag).HasMaxLength(64);
            e.Property(x => x.RequestedModel).HasMaxLength(64);
            e.Property(x => x.TargetModel).HasMaxLength(64);
            e.Property(x => x.Note).HasMaxLength(500);
            e.HasIndex(x => x.Position);
            e.HasQueryFilter(x => x.UpdateState != UpdateState.Deleted);
        });

        modelBuilder.Entity<ClientModelLimit>(e =>
        {
            e.ToTable("ClientModelLimit");
            e.Property(x => x.VirtualModel).HasMaxLength(64).IsRequired();
            e.HasIndex(x => new { x.ClientId, x.VirtualModel }).IsUnique().HasFilter("\"UpdateState\" <> 0");
            e.HasOne(x => x.Client).WithMany(c => c.ModelLimits).HasForeignKey(x => x.ClientId).OnDelete(DeleteBehavior.Cascade);
            e.HasQueryFilter(x => x.UpdateState != UpdateState.Deleted);
        });

        modelBuilder.Entity<UsageRecord>(e =>
        {
            e.ToTable("UsageRecord");
            e.Property(x => x.Source).HasConversion<int>();
            e.Property(x => x.Status).HasConversion<int>();
            e.Property(x => x.VirtualModel).HasMaxLength(64).IsRequired();
            e.Property(x => x.ProviderModel).HasMaxLength(200);
            e.Property(x => x.Error).HasMaxLength(500);
            e.HasIndex(x => x.CreateDate);
            e.HasIndex(x => new { x.ClientId, x.CreateDate });
            e.HasIndex(x => new { x.VirtualModel, x.CreateDate });
            e.HasIndex(x => new { x.AssistantId, x.CreateDate });
        });

        modelBuilder.Entity<PromptLog>(e =>
        {
            e.ToTable("PromptLog");
            e.Property(x => x.VirtualModel).HasMaxLength(64).IsRequired();
            e.Property(x => x.Request).IsRequired();
            e.HasIndex(x => x.CreateDate);
        });

        modelBuilder.Entity<Price>(e =>
        {
            e.ToTable("Price");
            e.Property(x => x.Model).HasMaxLength(200).IsRequired();
            e.Property(x => x.InputPerMillion).HasConversion<double>();
            e.Property(x => x.OutputPerMillion).HasConversion<double>();
            e.HasIndex(x => x.Model).IsUnique().HasFilter("\"UpdateState\" <> 0");
            e.HasQueryFilter(x => x.UpdateState != UpdateState.Deleted);
        });

        modelBuilder.Entity<Conversation>(e =>
        {
            e.ToTable("Conversation");
            e.Property(x => x.Title).HasMaxLength(200).IsRequired();
            e.Property(x => x.VirtualModel).HasMaxLength(64).IsRequired();
            e.HasIndex(x => new { x.UserId, x.LastMessageUtc });
            e.HasIndex(x => x.AgentId);
            e.HasIndex(x => x.AutomationId);
            e.Property(x => x.ThreadKey).HasMaxLength(320);
            e.HasIndex(x => new { x.AutomationId, x.ThreadKey });
        });

        modelBuilder.Entity<ChatMessage>(e =>
        {
            e.ToTable("ChatMessage");
            e.Property(x => x.Role).HasMaxLength(16).IsRequired();
            e.Property(x => x.VirtualModel).HasMaxLength(64);
            e.Property(x => x.ToolCallId).HasMaxLength(128);
            e.HasIndex(x => x.ConversationId);
            e.HasOne(x => x.Conversation).WithMany(c => c.Messages).HasForeignKey(x => x.ConversationId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<ChatFile>(e =>
        {
            e.ToTable("ChatFile");
            e.Property(x => x.Name).HasMaxLength(200).IsRequired();
            e.Property(x => x.MediaType).HasMaxLength(100).IsRequired();
            e.Property(x => x.Kind).HasConversion<int>();
            e.Property(x => x.Sha256).HasMaxLength(64).IsRequired();
            e.Property(x => x.StorageKey).HasMaxLength(32).IsRequired();
            e.Property(x => x.Source).HasConversion<int>();
            e.Property(x => x.TextNote).HasMaxLength(500);
            e.HasIndex(x => x.StorageKey).IsUnique();
            e.HasIndex(x => x.ConversationId);
            e.HasIndex(x => x.UserId);
        });

        modelBuilder.Entity<Assistant>(e =>
        {
            e.ToTable("Assistant");
            e.Property(x => x.Slug).HasMaxLength(64).IsRequired();
            e.Property(x => x.Name).HasMaxLength(100).IsRequired();
            e.Property(x => x.SystemPrompt).HasMaxLength(20000);
            e.Property(x => x.VirtualModel).HasMaxLength(64).IsRequired();
            e.Property(x => x.WelcomeText).HasMaxLength(1000);
            e.Property(x => x.AllowedOrigins).HasMaxLength(2000);
            e.HasIndex(x => x.Slug).IsUnique().HasFilter("\"UpdateState\" <> 0");
            e.HasQueryFilter(x => x.UpdateState != UpdateState.Deleted);
        });

        modelBuilder.Entity<AssistantTranscript>(e =>
        {
            e.ToTable("AssistantTranscript");
            e.Property(x => x.Visitor).HasMaxLength(32).IsRequired();
            e.HasIndex(x => new { x.AssistantId, x.CreateDate });
        });

        modelBuilder.Entity<Credential>(e =>
        {
            e.ToTable("Credential");
            e.Property(x => x.Name).HasMaxLength(64).IsRequired();
            e.Property(x => x.Kind).HasConversion<int>();
            e.Property(x => x.Host).HasMaxLength(255);
            e.Property(x => x.Username).HasMaxLength(128);
            e.Property(x => x.BaseUrl).HasMaxLength(500);
            e.Property(x => x.HeaderName).HasMaxLength(100);
            e.Property(x => x.Scheme).HasMaxLength(40);
            e.Property(x => x.PublicKey).HasMaxLength(4000);
            e.Property(x => x.Fingerprint).HasMaxLength(100);
            e.Property(x => x.SecretProtected).HasMaxLength(20000);
            e.Property(x => x.PassphraseProtected).HasMaxLength(2000);
            e.Property(x => x.HostKey).HasMaxLength(200);
            e.Property(x => x.Note).HasMaxLength(500);
            e.Property(x => x.BoundTo).HasMaxLength(64);
            e.Property(x => x.ManagedBy).HasMaxLength(64);
            e.Property(x => x.Settings).HasMaxLength(8000);
            e.Property(x => x.Secret2Protected).HasMaxLength(4000);
            e.HasIndex(x => x.Name).IsUnique().HasFilter("\"UpdateState\" <> 0");
            e.HasQueryFilter(x => x.UpdateState != UpdateState.Deleted);
        });

        modelBuilder.Entity<Agent>(e =>
        {
            e.ToTable("Agent");
            e.Property(x => x.Name).HasMaxLength(64).IsRequired();
            e.Property(x => x.Description).HasMaxLength(500);
            e.Property(x => x.VirtualModel).HasMaxLength(64).IsRequired();
            e.Property(x => x.Instructions).HasMaxLength(20000);
            e.Property(x => x.Access).HasConversion<int>();
            e.Property(x => x.AllowedCommands).HasMaxLength(4000);
            // The agents from before the files get them too.
            e.Property(x => x.Files).HasDefaultValue(true);
            e.HasIndex(x => x.Name).IsUnique().HasFilter("\"UpdateState\" <> 0");
            e.HasQueryFilter(x => x.UpdateState != UpdateState.Deleted);
        });

        modelBuilder.Entity<AgentCredential>(e =>
        {
            e.ToTable("AgentCredential");
            e.HasIndex(x => new { x.AgentId, x.CredentialId }).IsUnique();
            e.HasOne(x => x.Agent).WithMany(a => a.Credentials).HasForeignKey(x => x.AgentId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.Credential).WithMany().HasForeignKey(x => x.CredentialId).OnDelete(DeleteBehavior.Cascade);
            e.HasQueryFilter(x => x.Credential!.UpdateState != UpdateState.Deleted);
        });

        modelBuilder.Entity<ToolRun>(e =>
        {
            e.ToTable("ToolRun");
            e.Property(x => x.AgentName).HasMaxLength(64).IsRequired();
            e.Property(x => x.Username).HasMaxLength(128).IsRequired();
            e.Property(x => x.ToolCallId).HasMaxLength(128).IsRequired();
            e.Property(x => x.Tool).HasMaxLength(32).IsRequired();
            e.Property(x => x.FunctionName).HasMaxLength(64).IsRequired();
            e.Property(x => x.CredentialName).HasMaxLength(64);
            e.Property(x => x.Target).HasMaxLength(600);
            e.Property(x => x.Input).HasMaxLength(8000).IsRequired();
            e.Property(x => x.Arguments).HasMaxLength(20000).IsRequired();
            e.Property(x => x.Status).HasConversion<int>();
            e.Property(x => x.Reason).HasMaxLength(500);
            e.Property(x => x.FileIds).HasMaxLength(1000);
            e.HasIndex(x => x.CreateDate);
            e.HasIndex(x => new { x.ConversationId, x.Status });
            e.HasIndex(x => new { x.AgentId, x.CreateDate });
        });

        modelBuilder.Entity<Automation>(e =>
        {
            e.ToTable("Automation");
            e.Property(x => x.Name).HasMaxLength(64).IsRequired();
            e.Property(x => x.Task).HasMaxLength(20000).IsRequired();
            e.Property(x => x.Trigger).HasConversion<int>();
            e.Property(x => x.OnDay).HasConversion<int?>();
            e.Property(x => x.TimeZone).HasMaxLength(100).IsRequired();
            e.Property(x => x.WebhookTokenHash).HasMaxLength(128);
            e.Property(x => x.WebhookTokenHint).HasMaxLength(32);
            e.Property(x => x.MailWhen).HasConversion<int>();
            e.Property(x => x.MailTo).HasMaxLength(2600);
            e.Property(x => x.SourceFolder).HasMaxLength(200);
            e.Property(x => x.SourceFrom).HasMaxLength(2000);
            e.Property(x => x.SourceMatch).HasMaxLength(200);
            e.Property(x => x.SourceCursor).HasMaxLength(64);
            e.Property(x => x.SourceError).HasMaxLength(500);
            e.HasIndex(x => x.Name).IsUnique().HasFilter("\"UpdateState\" <> 0");
            e.HasIndex(x => x.NextRunUtc);
            e.HasIndex(x => x.SourceCredentialId);
            e.HasOne(x => x.Agent).WithMany().HasForeignKey(x => x.AgentId).OnDelete(DeleteBehavior.Restrict);
            e.HasQueryFilter(x => x.UpdateState != UpdateState.Deleted);
        });

        modelBuilder.Entity<AutomationRun>(e =>
        {
            e.ToTable("AutomationRun");
            e.Property(x => x.AutomationName).HasMaxLength(64).IsRequired();
            e.Property(x => x.Start).HasConversion<int>();
            e.Property(x => x.Status).HasConversion<int>();
            e.Property(x => x.Input).HasMaxLength(16000);
            e.Property(x => x.Result).HasMaxLength(20000);
            e.Property(x => x.Error).HasMaxLength(1000);
            e.Property(x => x.MailedTo).HasMaxLength(2600);
            e.Property(x => x.MailError).HasMaxLength(1000);
            e.Property(x => x.ReplyTo).HasMaxLength(320);
            e.Property(x => x.ReplyError).HasMaxLength(1000);
            e.HasIndex(x => new { x.AutomationId, x.CreateDate });
            e.HasIndex(x => x.Status);
        });

        modelBuilder.Entity<ConnectorEvent>(e =>
        {
            e.ToTable("ConnectorEvent");
            e.Property(x => x.Source).HasConversion<int>();
            e.Property(x => x.ExternalId).HasMaxLength(500).IsRequired();
            e.Property(x => x.Sender).HasMaxLength(320).IsRequired();
            e.Property(x => x.SenderName).HasMaxLength(200);
            e.Property(x => x.Subject).HasMaxLength(500);
            e.Property(x => x.Text).HasMaxLength(16000).IsRequired();
            e.Property(x => x.Reference).HasMaxLength(300);
            e.Ignore(x => x.AttachmentList);
            e.Property(x => x.Status).HasConversion<int>();
            e.Property(x => x.Note).HasMaxLength(500);
            e.HasIndex(x => new { x.AutomationId, x.ExternalId }).IsUnique();
            e.HasIndex(x => new { x.Status, x.AutomationId });
        });
    }

    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        ApplyAudit();
        return base.SaveChanges(acceptAllChangesOnSuccess);
    }

    public override Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        ApplyAudit();
        return base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
    }

    /// <summary>The entities whose delete is real (content and counts, see the class summary).</summary>
    private static bool HardDelete(AuditableEntity entity)
        => entity is UsageRecord or PromptLog or Conversation or ChatMessage or ChatFile or AssistantTranscript or UserSession or ModelRoute or ClientModelLimit or AgentCredential or ToolRun or AutomationRun
            or ConnectorEvent;

    /// <summary>Fills audit columns and turns deletes into soft deletes (except <see cref="HardDelete"/>).</summary>
    private void ApplyAudit()
    {
        var now = DateTime.UtcNow;
        var userId = _currentUser.UserId;

        foreach (var entry in ChangeTracker.Entries<AuditableEntity>())
        {
            switch (entry.State)
            {
                case EntityState.Added:
                    entry.Entity.CreateDate = now;
                    entry.Entity.CreateUserId = userId;
                    entry.Entity.UpdateDate = now;
                    entry.Entity.UpdateUserId = userId;
                    entry.Entity.UpdateState = UpdateState.Created;
                    break;

                case EntityState.Modified:
                    entry.Entity.UpdateDate = now;
                    entry.Entity.UpdateUserId = userId;
                    if (entry.Entity.UpdateState != UpdateState.Deleted)
                    {
                        entry.Entity.UpdateState = UpdateState.Updated;
                    }

                    break;

                case EntityState.Deleted when !HardDelete(entry.Entity):
                    // Soft delete: keep the row, flag it and hide it via the query filter.
                    entry.State = EntityState.Modified;
                    entry.Entity.UpdateDate = now;
                    entry.Entity.UpdateUserId = userId;
                    entry.Entity.UpdateState = UpdateState.Deleted;
                    break;
            }
        }
    }
}
