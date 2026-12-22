using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;

namespace JSONColdStore.Tests;

// A unique value that a change in the same SaveChanges frees can be taken by another record of that save. What is
// stored in the end is what EF Core's InMemory provider stores (it checks no unique index; the refusals are here).
public sealed class JsonColdStoreFreedUniqueValueTests
{
    public sealed class Account
    {
        public int Id { get; set; }
        public string Email { get; set; } = "";
        public int Region { get; set; }
        public string Number { get; set; } = "";
    }

    private sealed class Context(string? directory, string? inMemoryName, string? key = null) : DbContext
    {
        public DbSet<Account> Accounts => Set<Account>();

        protected override void OnConfiguring(DbContextOptionsBuilder options)
        {
            if (directory is null)
                options.UseInMemoryDatabase(inMemoryName!).ConfigureWarnings(warnings =>
                    warnings.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.InMemoryEventId.TransactionIgnoredWarning));
            else
                options.UseJsonColdStoreDatabase(directory, store =>
                {
                    store.UseFsyncOnWrite(false);
                    store.UseFullScanPolicy(JsonColdStoreScanPolicy.AllowSilentScans);
                    if (key is not null)
                        store.UseEncryptionKey(JsonColdStoreEncryptionKey.FromBase64(key));
                });
        }

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Account>().Property(account => account.Id).ValueGeneratedNever();
            modelBuilder.Entity<Account>().HasIndex(account => account.Email).IsUnique();
            modelBuilder.Entity<Account>().HasIndex(account => new { account.Region, account.Number }).IsUnique();
        }

        public Account Get(int id) => Accounts.Single(account => account.Id == id);
    }

    private static readonly Dictionary<string, Action<Context>> Changes = new()
    {
        ["changed, then taken by a new record"] = c =>
        {
            c.Get(1).Email = "x";
            c.Add(New(9, "a"));
        },
        ["taken by a new record, then changed"] = c =>
        {
            c.Add(New(9, "a"));
            c.Get(1).Email = "x";
        },
        ["taken by a stored record"] = c =>
        {
            c.Get(2).Email = "a";
            c.Get(1).Email = "x";
        },
        ["swapped"] = c =>
        {
            c.Get(1).Email = "b";
            c.Get(2).Email = "a";
        },
        ["passed on in a chain"] = c =>
        {
            c.Get(1).Email = "b";
            c.Get(2).Email = "c";
            c.Get(3).Email = "x";
        },
        ["passed round in a ring"] = c =>
        {
            c.Get(1).Email = "b";
            c.Get(2).Email = "c";
            c.Get(3).Email = "a";
        },
        ["changed and deleted at once"] = c =>
        {
            c.Get(1).Email = "b";
            c.Remove(c.Get(2));
            c.Add(New(9, "a"));
        },
        ["swapped in an index over two properties"] = c =>
        {
            (c.Get(1).Number, c.Get(2).Number) = (c.Get(2).Number, c.Get(1).Number);
        },
    };

    public static TheoryData<string, bool, bool> Cases()
    {
        var data = new TheoryData<string, bool, bool>();
        foreach (var name in Changes.Keys)
        {
            foreach (var encrypted in new[] { false, true })
            {
                data.Add(name, encrypted, false);
                data.Add(name, encrypted, true);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void AFreedValueIsTakenInTheSameSave(string name, bool encrypted, bool inTransaction) => InStore(encrypted, (directory, key) =>
    {
        var inMemoryName = Guid.NewGuid().ToString("N");
        var expected = Run(() => new Context(null, inMemoryName));
        Assert.Equal(expected, Run(() => new Context(directory, null, key)));

        // The index finds each record under its new value only.
        using var reader = new Context(directory, null, key);
        foreach (var account in reader.Accounts.AsNoTracking().ToList())
            Assert.Equal(account.Id, reader.Accounts.AsNoTracking().Single(row => row.Email == account.Email).Id);
        var held = reader.Accounts.AsNoTracking().OrderBy(row => row.Id).First();

        // And the value is still unique for the next save.
        reader.Add(New(50, held.Email));
        Assert.Throws<InvalidOperationException>(() => reader.SaveChanges());

        string Run(Func<Context> open)
        {
            using (var context = open())
            {
                context.AddRange(New(1, "a"), New(2, "b"), New(3, "c"));
                context.SaveChanges();
            }

            using (var context = open())
            {
                using var transaction = inTransaction ? context.Database.BeginTransaction() : null;
                Changes[name](context);
                context.SaveChanges();
                transaction?.Commit();
            }

            using var after = open();
            return Shown(after);
        }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AValueThatIsNotFreedIsStillRefused(bool encrypted) => InStore(encrypted, (directory, key) =>
    {
        using (var context = new Context(directory, null, key))
        {
            context.AddRange(New(1, "a"), New(2, "b"), New(3, "c"));
            context.SaveChanges();
        }

        string before;
        using (var context = new Context(directory, null, key))
            before = Shown(context);

        // held by a record that this save does not touch
        Refused(c =>
        {
            c.Get(1).Email = "x";
            c.Get(2).Email = "c";
        });

        // the record is written, but keeps the value
        Refused(c =>
        {
            c.Get(1).Region = 5;
            c.Add(New(9, "a"));
        });

        // freed once, taken twice
        Refused(c =>
        {
            c.Get(1).Email = "x";
            c.Add(New(8, "a"));
            c.Add(New(9, "a"));
        });

        void Refused(Action<Context> change)
        {
            using (var context = new Context(directory, null, key))
            {
                change(context);
                Assert.Throws<InvalidOperationException>(() => context.SaveChanges());
            }

            using var after = new Context(directory, null, key);
            Assert.Equal(before, Shown(after));
        }
    });

    private static Account New(int id, string email) => new() { Id = id, Email = email, Region = 1, Number = "n" + id };

    private static string Shown(Context context) => string.Join(";", context.Accounts
        .AsNoTracking()
        .OrderBy(account => account.Id)
        .ToList()
        .Select(account => $"{account.Id}={account.Email}/{account.Region}/{account.Number}"));

    private static void InStore(bool encrypted, Action<string, string?> test)
    {
        var directory = Directory.CreateTempSubdirectory("jsoncoldstore-freed-value-").FullName;
        try
        {
            test(directory, encrypted ? Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)) : null);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }
}
