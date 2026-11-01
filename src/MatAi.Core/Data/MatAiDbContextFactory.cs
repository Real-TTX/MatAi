using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace MatAi.Core.Data;

/// <summary>
/// Design-time factory used by the EF Core tools (<c>dotnet ef migrations …</c>): the context against a throwaway SQLite file and a system user accessor,
/// so migrations can be created without booting the web host.
/// </summary>
public sealed class MatAiDbContextFactory : IDesignTimeDbContextFactory<MatAiDbContext>
{
    public MatAiDbContext CreateDbContext(string[] args)
    {
        var options = new DbContextOptionsBuilder<MatAiDbContext>()
            .UseSqlite("Data Source=matai-design.db")
            .Options;

        return new MatAiDbContext(options, new SystemCurrentUserAccessor());
    }
}
