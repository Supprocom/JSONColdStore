using Microsoft.EntityFrameworkCore;

namespace JSONColdStore.Tests;

public sealed class JsonColdStoreQueryFilterTests
{
    [Fact]
    public void ContextsSeeOnlyTheirOwnTenantRows()
    {
        var directory = SeededStore();
        using var tenantOne = CreateContext(directory, 1);
        using var tenantTwo = CreateContext(directory, 2);

        Assert.Equal([1, 3, 4, 7], tenantOne.Tasks.OrderBy(task => task.Id).Select(task => task.Id).ToArray());
        Assert.Equal([5, 6], tenantTwo.Tasks.OrderBy(task => task.Id).Select(task => task.Id).ToArray());
        Assert.Equal(4, tenantOne.Tasks.Count());
        Assert.Equal(2, tenantTwo.Tasks.Count());
        Assert.True(tenantOne.Tasks.Any(task => task.Id == 1));
        Assert.False(tenantTwo.Tasks.Any(task => task.Id == 1));
        Assert.Equal(1, tenantOne.Tasks.OrderBy(task => task.Id).First().Id);
        Assert.Equal(5, tenantTwo.Tasks.OrderBy(task => task.Id).First().Id);
        Assert.Equal(7, tenantOne.Tasks.Single(task => task.Id == 7).Id);
        Assert.Throws<InvalidOperationException>(() => tenantOne.Tasks.Single(task => task.Id == 5));
        Assert.Null(tenantOne.Tasks.SingleOrDefault(task => task.Id == 5));
    }

    [Fact]
    public void FindHonorsTheTenantFilter()
    {
        var directory = SeededStore();
        using var tenantOne = CreateContext(directory, 1);

        Assert.Equal(1, tenantOne.Tasks.Find(1)?.Id);
        Assert.Null(tenantOne.Tasks.Find(5));
    }

    [Fact]
    public void IgnoreQueryFiltersShowsEveryRow()
    {
        var directory = SeededStore();
        using var tenantOne = CreateContext(directory, 1, JsonColdStoreScanPolicy.AllowSilentScans);

        Assert.Equal(7, tenantOne.Tasks.IgnoreQueryFilters().Count());
    }

    [Fact]
    public void IgnoringANamedFilterKeepsTheOtherFilters()
    {
        var directory = SeededStore();
        using var tenantOne = CreateContext(directory, 1);

        var ids = tenantOne.Tasks
            .IgnoreQueryFilters(["SoftDelete"])
            .OrderBy(task => task.Id)
            .Select(task => task.Id)
            .ToArray();

        Assert.Equal([1, 2, 3, 4, 7], ids);
    }

    [Fact]
    public void FilteredQueriesUseTheTenantIndexUnderTheDefaultScanPolicy()
    {
        var directory = SeededStore();
        using var tenantTwo = CreateContext(directory, 2);

        Assert.Single(tenantTwo.Projects.ToList());
        Assert.Equal(2, tenantTwo.Tasks.ToList().Count);
    }

    [Fact]
    public void CollectionIncludeDropsRelatedRowsTheTargetFilterRejects()
    {
        var directory = SeededStore();
        using var tenantOne = CreateContext(directory, 1);
        using var tenantTwo = CreateContext(directory, 2);

        var projects = tenantOne.Projects.Include(project => project.Tasks).OrderBy(project => project.Id).ToList();
        Assert.Equal([1, 2], projects.Select(project => project.Id).ToArray());
        Assert.Equal([1], projects[0].Tasks.Select(task => task.Id).OrderBy(id => id).ToArray());
        Assert.Equal([4, 7], projects[1].Tasks.Select(task => task.Id).OrderBy(id => id).ToArray());

        var other = tenantTwo.Projects.Include(project => project.Tasks).Single();
        Assert.Equal([5, 6], other.Tasks.Select(task => task.Id).OrderBy(id => id).ToArray());
    }

    [Fact]
    public void RequiredReferenceIncludeDropsParentWhosePrincipalIsFiltered()
    {
        var directory = SeededStore();
        using var tenantOne = CreateContext(directory, 1);

        var withInclude = tenantOne.Tasks.Include(task => task.Project).OrderBy(task => task.Id).ToList();
        Assert.Equal([1, 4, 7], withInclude.Select(task => task.Id).ToArray());
        Assert.All(withInclude, task => Assert.NotNull(task.Project));

        var withoutInclude = tenantOne.Tasks.AsNoTracking().OrderBy(task => task.Id).ToList();
        Assert.Equal([1, 3, 4, 7], withoutInclude.Select(task => task.Id).ToArray());
    }

    [Fact]
    public void RequiredReferenceIncludeDropsParentBeforePaging()
    {
        var directory = SeededStore();
        using var tenantOne = CreateContext(directory, 1);

        var page = tenantOne.Tasks.Include(task => task.Project).OrderBy(task => task.Id).Skip(1).Take(1).ToList();

        Assert.Equal([4], page.Select(task => task.Id).ToArray());
    }

    [Fact]
    public void OptionalReferenceStaysNullWhenItsTargetIsFiltered()
    {
        var directory = SeededStore();
        using var tenantOne = CreateContext(directory, 1);

        var task = tenantOne.Tasks.Include(item => item.Parent).Single(item => item.Id == 4);

        Assert.Equal(5, task.ParentId);
        Assert.Null(task.Parent);
    }

    [Fact]
    public void SkipNavigationIncludeDropsFilteredTargets()
    {
        var directory = SeededStore();
        using var tenantOne = CreateContext(directory, 1);

        var task = tenantOne.Tasks.Include(item => item.Tags).Single(item => item.Id == 7);

        Assert.Equal([1], task.Tags.Select(tag => tag.Id).ToArray());
    }

    [Fact]
    public void PagingAppliesAfterFiltering()
    {
        var directory = SeededStore();
        using var tenantOne = CreateContext(directory, 1);

        var page = tenantOne.Tasks.OrderBy(task => task.Id).Skip(1).Take(2).Select(task => task.Id).ToArray();

        Assert.Equal([3, 4], page);
    }

    [Fact]
    public void DeeperRequiredPrincipalDropsTheChainThroughRequiredReferences()
    {
        var directory = ChainStore();
        using var tenantOne = CreateContext(directory, 1);

        var shallow = tenantOne.Tasks.Include(task => task.Project).OrderBy(task => task.Id).ToList();
        Assert.Equal([1, 4, 7, 8, 9], shallow.Select(task => task.Id).ToArray());

        var deep = tenantOne.Tasks
            .AsNoTracking()
            .Include(task => task.Project)
            .ThenInclude(project => project!.Owner)
            .OrderBy(task => task.Id)
            .ToList();
        Assert.Equal([1, 4, 7, 9], deep.Select(task => task.Id).ToArray());
        Assert.All(deep, task => Assert.NotNull(task.Project!.Owner));
    }

    [Fact]
    public void DeeperRequiredPrincipalClearsAnOptionalReference()
    {
        var directory = ChainStore();
        using var tenantOne = CreateContext(directory, 1);

        var task = tenantOne.Tasks
            .AsNoTracking()
            .Include(item => item.Parent)
            .ThenInclude(parent => parent!.Project)
            .Single(item => item.Id == 9);

        Assert.Equal(3, task.ParentId);
        Assert.Null(task.Parent);
    }

    [Fact]
    public void MissingRequiredPrincipalDropsTheDependent()
    {
        var directory = ChainStore();
        using var tenantOne = CreateContext(directory, 1);

        Assert.Contains(10, tenantOne.Tasks.AsNoTracking().Select(task => task.Id).ToArray());
        var withInclude = tenantOne.Tasks.AsNoTracking().Include(task => task.Project).ToList().Select(task => task.Id).ToArray();
        Assert.DoesNotContain(10, withInclude);
    }

    [Fact]
    public void DeeperRequiredPrincipalRemovesElementsFromCollections()
    {
        var directory = ChainStore();
        using var tenantOne = CreateContext(directory, 1);

        var project = tenantOne.Projects
            .AsNoTracking()
            .Include(item => item.Tasks)
            .ThenInclude(task => task.Project)
            .ThenInclude(owner => owner!.Owner)
            .Single(item => item.Id == 4);

        Assert.Empty(project.Tasks);
    }

    [Fact]
    public void ClosureCapturedContextReadsTheExecutingContext()
    {
        var directory = Path.Combine(
            Path.GetTempPath(),
            "jsoncoldstore-tests",
            "query-filters-closure-" + Guid.NewGuid().ToString("N"));
        using (var seed = CreateClosureContext(directory, 0))
        {
            seed.Database.EnsureCreated();
            seed.Tags.AddRange(
                new FilterTag { Id = 1, TenantId = 1, Name = "a" },
                new FilterTag { Id = 2, TenantId = 2, Name = "b" });
            seed.SaveChanges();
        }

        using var tenantOne = CreateClosureContext(directory, 1);
        using var tenantTwo = CreateClosureContext(directory, 2);

        Assert.Equal([1], tenantOne.Tags.Select(tag => tag.Id).ToArray());
        Assert.Equal([2], tenantTwo.Tags.Select(tag => tag.Id).ToArray());
    }

    private static string ChainStore()
    {
        var directory = SeededStore();
        using var seed = CreateContext(directory, 0);
        seed.AddRange(
            new FilterProject { Id = 4, TenantId = 1, OwnerId = 2, Name = "p4" },
            new FilterTask { Id = 8, TenantId = 1, ProjectId = 4, Title = "t8" },
            new FilterTask { Id = 9, TenantId = 1, ProjectId = 1, Title = "t9", ParentId = 3 },
            new FilterTask { Id = 10, TenantId = 1, ProjectId = 99, Title = "t10" });
        seed.SaveChanges();
        return directory;
    }

    private static ClosureContext CreateClosureContext(string directory, int tenantId)
    {
        var builder = new DbContextOptionsBuilder<ClosureContext>();
        builder.UseJsonColdStoreDatabase(directory, store => store.UseFsyncOnWrite(false));
        return new ClosureContext(builder.Options, tenantId);
    }

    private sealed class ClosureContext(DbContextOptions<ClosureContext> options, int tenantId) : DbContext(options)
    {
        public int Tenant { get; } = tenantId;

        public DbSet<FilterTag> Tags => Set<FilterTag>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            var ctx = this;
            modelBuilder.Entity<FilterTag>(entity =>
            {
                entity.HasKey(value => value.Id);
                entity.Property(value => value.Id).ValueGeneratedNever();
                entity.Ignore(value => value.Tasks);
                entity.HasIndex(value => value.TenantId);
                entity.HasQueryFilter(value => value.TenantId == ctx.Tenant);
            });
        }
    }

    private static string SeededStore()
    {
        var directory = Path.Combine(
            Path.GetTempPath(),
            "jsoncoldstore-tests",
            "query-filters-" + Guid.NewGuid().ToString("N"));
        using var seed = CreateContext(directory, 0);
        seed.Database.EnsureCreated();
        var tagOne = new FilterTag { Id = 1, TenantId = 1, Name = "a" };
        var tagTwo = new FilterTag { Id = 2, TenantId = 2, Name = "b" };
        seed.AddRange(
            new FilterTenant { Id = 1, TenantId = 1, Name = "one" },
            new FilterTenant { Id = 2, TenantId = 2, Name = "two" },
            new FilterProject { Id = 1, TenantId = 1, OwnerId = 1, Name = "p1" },
            new FilterProject { Id = 2, TenantId = 1, OwnerId = 1, Name = "p2" },
            new FilterProject { Id = 3, TenantId = 2, OwnerId = 2, Name = "p3" },
            tagOne,
            tagTwo,
            new FilterTask { Id = 1, TenantId = 1, ProjectId = 1, Title = "t1", Tags = [tagOne] },
            new FilterTask { Id = 2, TenantId = 1, ProjectId = 1, Title = "t2", IsDeleted = true },
            new FilterTask { Id = 3, TenantId = 1, ProjectId = 3, Title = "t3" },
            new FilterTask { Id = 4, TenantId = 1, ProjectId = 2, Title = "t4", ParentId = 5 },
            new FilterTask { Id = 5, TenantId = 2, ProjectId = 3, Title = "t5" },
            new FilterTask { Id = 6, TenantId = 2, ProjectId = 3, Title = "t6" },
            new FilterTask { Id = 7, TenantId = 1, ProjectId = 2, Title = "t7", Tags = [tagOne, tagTwo] });
        seed.SaveChanges();
        return directory;
    }

    private static FilterContext CreateContext(
        string directory,
        int tenantId,
        JsonColdStoreScanPolicy scanPolicy = JsonColdStoreScanPolicy.FailUnlessExplicit)
    {
        var builder = new DbContextOptionsBuilder<FilterContext>();
        builder.UseJsonColdStoreDatabase(
            directory,
            store => store.UseFsyncOnWrite(false).UseFullScanPolicy(scanPolicy));
        return new FilterContext(builder.Options, tenantId);
    }

    private sealed class FilterContext(DbContextOptions<FilterContext> options, int tenantId) : DbContext(options)
    {
        private readonly int _currentTenantId = tenantId;

        public DbSet<FilterTenant> Tenants => Set<FilterTenant>();

        public DbSet<FilterProject> Projects => Set<FilterProject>();

        public DbSet<FilterTask> Tasks => Set<FilterTask>();

        public DbSet<FilterTag> Tags => Set<FilterTag>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<FilterTenant>(entity =>
            {
                entity.HasKey(value => value.Id);
                entity.Property(value => value.Id).ValueGeneratedNever();
                entity.HasIndex(value => value.TenantId);
                entity.HasQueryFilter(value => value.TenantId == _currentTenantId);
            });
            modelBuilder.Entity<FilterProject>(entity =>
            {
                entity.HasKey(value => value.Id);
                entity.Property(value => value.Id).ValueGeneratedNever();
                entity.HasIndex(value => value.TenantId);
                entity.HasQueryFilter(value => value.TenantId == _currentTenantId);
                entity.HasOne(value => value.Owner)
                    .WithMany()
                    .HasForeignKey(value => value.OwnerId)
                    .IsRequired();
            });
            modelBuilder.Entity<FilterTag>(entity =>
            {
                entity.HasKey(value => value.Id);
                entity.Property(value => value.Id).ValueGeneratedNever();
                entity.HasIndex(value => value.TenantId);
                entity.HasQueryFilter(value => value.TenantId == _currentTenantId);
            });
            modelBuilder.Entity<FilterTask>(entity =>
            {
                entity.HasKey(value => value.Id);
                entity.Property(value => value.Id).ValueGeneratedNever();
                entity.HasIndex(value => value.TenantId);
                entity.HasQueryFilter("Tenant", value => value.TenantId == _currentTenantId);
                entity.HasQueryFilter("SoftDelete", value => !value.IsDeleted);
                entity.HasOne(value => value.Project)
                    .WithMany(value => value.Tasks)
                    .HasForeignKey(value => value.ProjectId)
                    .IsRequired();
                entity.HasOne(value => value.Parent)
                    .WithMany()
                    .HasForeignKey(value => value.ParentId)
                    .IsRequired(false);
                entity.HasMany(value => value.Tags).WithMany(value => value.Tasks);
            });
        }
    }

    private sealed class FilterTenant
    {
        public int Id { get; set; }

        public int TenantId { get; set; }

        public string Name { get; set; } = string.Empty;
    }

    private sealed class FilterProject
    {
        public int Id { get; set; }

        public int TenantId { get; set; }

        public string Name { get; set; } = string.Empty;

        public int OwnerId { get; set; }

        public FilterTenant? Owner { get; set; }

        public List<FilterTask> Tasks { get; set; } = [];
    }

    private sealed class FilterTask
    {
        public int Id { get; set; }

        public int TenantId { get; set; }

        public string Title { get; set; } = string.Empty;

        public bool IsDeleted { get; set; }

        public int ProjectId { get; set; }

        public FilterProject? Project { get; set; }

        public int? ParentId { get; set; }

        public FilterTask? Parent { get; set; }

        public List<FilterTag> Tags { get; set; } = [];
    }

    private sealed class FilterTag
    {
        public int Id { get; set; }

        public int TenantId { get; set; }

        public string Name { get; set; } = string.Empty;

        public List<FilterTask> Tasks { get; set; } = [];
    }
}
