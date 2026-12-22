using JSONColdStore;
using Microsoft.EntityFrameworkCore;

namespace JSONColdStore.CrashApp;

public sealed class TokenNote
{
    public int Id { get; set; }

    public string Text { get; set; } = "";

    public byte[] Version { get; set; } = [];
}

public sealed class TokenContext(string folder) : DbContext
{
    public DbSet<TokenNote> Notes => Set<TokenNote>();

    protected override void OnConfiguring(DbContextOptionsBuilder options) =>
        options.UseJsonColdStoreDatabase(folder);

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<TokenNote>().Property(note => note.Id).ValueGeneratedNever();
        modelBuilder.Entity<TokenNote>().Property(note => note.Version).IsRowVersion();
    }
}
