using Microsoft.EntityFrameworkCore;

namespace JSONColdStore.Tests;

// What is missing reads as null in a query, as in EF Core: a stored null, a related record that is not there,
// and Max of nothing. The expected values are what EF Core's InMemory provider answers.
public sealed class JsonColdStoreNullSemanticsTests
{
    [Fact]
    public void AMethodOfAStoredNullLeavesTheRowOut()
    {
        using var directory = new TempDir();
        using var db = Seeded(directory.Path);
        var people = db.People.AsNoTracking();

        Assert.Equal([1], people.Where(p => p.Name!.ToLower() == "a").AsEnumerable().Select(p => p.Id).ToArray());
        Assert.Equal(2, people.Count(p => p.Name!.Length > 0));
        Assert.Equal([2], people.Where(p => !p.Name!.StartsWith("A")).AsEnumerable().Select(p => p.Id).ToArray());
        Assert.Equal([1], people.Where(p => p.Name!.Equals("A")).AsEnumerable().Select(p => p.Id).ToArray());
        IEnumerable<string?> lower = ["a", "b", null];
        Assert.Equal(lower, people.OrderBy(p => p.Id).Select(p => p.Name!.ToLower()));
        Assert.Throws<InvalidOperationException>(() => people.Select(p => p.Name!.Length).ToList());
    }

    [Fact]
    public void AValueOfAMissingRelatedRecordIsInNoList()
    {
        using var directory = new TempDir();
        using var db = Seeded(directory.Path);
        var ids = new List<int> { 1, 2 };

        Assert.Equal([1], db.People.AsNoTracking().Where(p => ids.Contains(p.Team!.Id)).AsEnumerable().Select(p => p.Id).ToArray());
        Assert.Equal(
            [2, 3],
            db.People.AsNoTracking().Where(p => !ids.Contains(p.Team!.Id)).AsEnumerable().Select(p => p.Id).Order().ToArray());
        Assert.Equal([1], db.People.AsNoTracking().Where(p => Math.Abs(p.Team!.Id) > 0).AsEnumerable().Select(p => p.Id).ToArray());
    }

    [Fact]
    public void MaxOfAnEmptyCollectionIsNull()
    {
        using var directory = new TempDir();
        using var db = Seeded(directory.Path);
        var teams = db.Teams.AsNoTracking();

        Assert.Equal([1], teams.Where(t => t.Members.Max(p => p.Id) > 0).AsEnumerable().Select(t => t.Id).ToArray());
        Assert.Equal(0, teams.Count(t => t.Id == 2 && t.Members.Min(p => p.Id) < 100));
        Assert.Throws<InvalidOperationException>(() => teams.Select(t => t.Members.Max(p => p.Id)).ToList());
    }

    [Fact]
    public void ExecuteUpdateDoesNotWriteADefaultForAMissingValue()
    {
        using var directory = new TempDir();
        using var db = Seeded(directory.Path);

        Assert.Throws<InvalidOperationException>(() => db.People.Where(p => p.Id == 3)
            .ExecuteUpdate(s => s.SetProperty(p => p.Score, p => p.Name!.Length)));
        Assert.Equal(5, db.People.AsNoTracking().Single(p => p.Id == 3).Score);
    }

    // Person 3 has no name and no team; team 2 has no members.
    private static NullDb Seeded(string path)
    {
        var db = new NullDb(path);
        db.Database.EnsureCreated();
        db.Teams.AddRange(new NullTeam { Id = 1 }, new NullTeam { Id = 2 });
        db.People.AddRange(
            new NullPerson { Id = 1, Name = "A", TeamId = 1, Score = 5 },
            new NullPerson { Id = 2, Name = "B", Score = 5 },
            new NullPerson { Id = 3, Score = 5 });
        db.SaveChanges();
        db.ChangeTracker.Clear();
        return db;
    }

    private sealed class NullDb(string path) : DbContext
    {
        public DbSet<NullPerson> People => Set<NullPerson>();

        public DbSet<NullTeam> Teams => Set<NullTeam>();

        protected override void OnConfiguring(DbContextOptionsBuilder options) =>
            options.UseJsonColdStoreDatabase(
                path,
                store => store.UseFsyncOnWrite(false).UseFullScanPolicy(JsonColdStoreScanPolicy.AllowSilentScans));

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<NullTeam>(entity =>
            {
                entity.Property(t => t.Id).ValueGeneratedNever();
                entity.HasMany(t => t.Members).WithOne(p => p.Team).HasForeignKey(p => p.TeamId);
            });
            modelBuilder.Entity<NullPerson>().Property(p => p.Id).ValueGeneratedNever();
        }
    }

    private sealed class NullTeam
    {
        public int Id { get; set; }

        public List<NullPerson> Members { get; set; } = [];
    }

    private sealed class NullPerson
    {
        public int Id { get; set; }

        public string? Name { get; set; }

        public int Score { get; set; }

        public int? TeamId { get; set; }

        public NullTeam? Team { get; set; }
    }

    private sealed class TempDir : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(), "jcs-null-" + Guid.NewGuid().ToString("N"));

        public void Dispose()
        {
            try
            {
                Directory.Delete(Path, true);
            }
            catch (IOException)
            {
            }
        }
    }
}
