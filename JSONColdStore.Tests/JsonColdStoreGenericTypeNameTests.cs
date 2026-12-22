using System.Reflection;
using System.Reflection.Emit;
using JSONColdStore.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace JSONColdStore.Tests;

/// <summary>
/// The full name of a generic type holds the assembly and version of each type argument. A store finds the records of
/// such a type also when a version there changed: a .NET update, or a new version of the app.
/// </summary>
public sealed class JsonColdStoreGenericTypeNameTests : IDisposable
{
    private readonly string _directory = Path.Combine(
        Path.GetTempPath(), "jsoncoldstore-tests", "generic-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_directory))
            Directory.Delete(_directory, recursive: true);
    }

    [Fact]
    public void RecordsAreFoundAfterTheVersionOfATypeArgumentChanges()
    {
        Save(Argument("1.0.0.0"), _directory, 1);

        Assert.Equal([1], Ids(Argument("2.0.0.0"), _directory));
    }

    [Fact]
    public void ANewTypeIsStoredWithoutTheAssemblyParts()
    {
        Save(Argument("1.0.0.0"), _directory, 1);

        var name = Assert.Single(FolderNames(_directory));
        Assert.EndsWith("+Box`1[[Shared.Argument]]", name, StringComparison.Ordinal);
    }

    [Fact]
    public void AFolderNamedByTheFullNameIsKeptAndUsed()
    {
        var first = Argument("1.0.0.0");
        Save(first, _directory, 1);
        var full = NameFolderByTheFullName(_directory, first);

        var second = Argument("2.0.0.0");
        Assert.Equal([1], Ids(second, _directory));
        Save(second, _directory, 2);

        Assert.Equal([full], FolderNames(_directory));
        Assert.Equal([1, 2], Ids(Argument("3.0.0.0"), _directory));
    }

    [Fact]
    public void OfTwoFoldersWithFullNamesTheExactOneWinsElseTheOneWrittenLast()
    {
        var first = Argument("1.0.0.0");
        var third = Argument("3.0.0.0");
        var other = Path.Combine(_directory, "other");
        var store = Path.Combine(_directory, "store");
        Save(first, store, 1);
        var older = NameFolderByTheFullName(store, first);
        Save(third, other, 3);
        var newer = NameFolderByTheFullName(other, third);
        var moved = FolderPath(store, newer);
        Directory.Move(FolderPath(other, newer), moved);
        foreach (var file in Directory.GetFiles(FolderPath(store, older), "*", SearchOption.AllDirectories))
            File.SetLastWriteTimeUtc(file, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));

        var warnings = new List<string>();
        Assert.Equal([3], Ids(Argument("2.0.0.0"), store, warnings));
        Assert.Equal([1], Ids(first, store));

        var warning = Assert.Single(warnings);
        Assert.Contains(Path.GetFileName(FolderPath(store, older)), warning, StringComparison.Ordinal);
        Assert.Equal(2, FolderNames(store).Length);
    }

    [Fact]
    public void TheFolderWithoutTheAssemblyPartsWinsAlsoOverTheExactName()
    {
        var argument = Argument("1.0.0.0");
        var other = Path.Combine(_directory, "other");
        var store = Path.Combine(_directory, "store");
        Save(argument, store, 1);
        // What an earlier version that saves into the same store adds: a folder with the full name.
        Save(argument, other, 2);
        var full = NameFolderByTheFullName(other, argument);
        Directory.Move(FolderPath(other, full), FolderPath(store, full));

        var warnings = new List<string>();
        Assert.Equal([1], Ids(argument, store, warnings));

        Assert.Contains(Path.GetFileName(FolderPath(store, full)), Assert.Single(warnings), StringComparison.Ordinal);
        Save(argument, store, 3);
        Assert.Equal([1, 3], Ids(argument, store));
        Assert.Equal(2, FolderNames(store).Length);
    }

    // Two assemblies of different names with a type of the same name: the names of Box of each are equal without the
    // assembly parts.
    [Fact]
    public void AModelCannotHoldTwoTypesThatDifferInTheAssemblyOnly()
    {
        var first = typeof(Box<>).MakeGenericType(Argument("1.0.0.0"));
        var second = typeof(Box<>).MakeGenericType(Argument("1.0.0.0", "JsonColdStoreOtherArgument"));
        var builder = new ModelBuilder();

        var refused = Record.Exception(() =>
        {
            builder.Entity(first);
            builder.Entity(second);
        });

        Assert.True(
            refused is not null || builder.Model.GetEntityTypes().Count() < 2,
            string.Join(", ", builder.Model.GetEntityTypes().Select(type => type.ClrType.FullName)));
    }

    [Fact]
    public void ANonGenericTypeKeepsItsName()
    {
        using var context = new PlainContext(_directory);
        context.Add(new Plain { Id = 1 });
        context.SaveChanges();

        Assert.Equal([typeof(Plain).FullName!], FolderNames(_directory));
    }

    // A type of the same name from an assembly of the same name: what two versions of an app see.
    private static Type Argument(string version, string assembly = "JsonColdStoreSharedArgument")
    {
        var name = new AssemblyName(assembly) { Version = new Version(version) };
        return AssemblyBuilder.DefineDynamicAssembly(name, AssemblyBuilderAccess.Run)
            .DefineDynamicModule(name.Name!)
            .DefineType("Shared.Argument", TypeAttributes.Public | TypeAttributes.Class)
            .CreateType();
    }

    private static void Save(Type argument, string directory, int id) => Call(nameof(SaveOf), argument, directory, id);

    private static int[] Ids(Type argument, string directory, List<string>? warnings = null) =>
        (int[])Call(nameof(IdsOf), argument, directory, warnings)!;

    private static object? Call(string method, Type argument, params object?[] arguments) =>
        typeof(JsonColdStoreGenericTypeNameTests)
            .GetMethod(method, BindingFlags.NonPublic | BindingFlags.Static)!
            .MakeGenericMethod(argument)
            .Invoke(null, BindingFlags.DoNotWrapExceptions, null, arguments, null);

    private static void SaveOf<T>(string directory, int id)
    {
        using var context = new BoxContext<T>(directory, null);
        context.Add(new Box<T> { Id = id });
        context.SaveChanges();
    }

    private static int[] IdsOf<T>(string directory, List<string>? warnings)
    {
        using var context = new BoxContext<T>(directory, warnings);
        return context.Set<Box<T>>().AsNoTracking().AsEnumerable().Select(box => box.Id).Order().ToArray();
    }

    private static string FolderPath(string directory, string name) =>
        Path.Combine(directory, "entities", JsonColdStoreNameEncoder.EncodePathSegment(name));

    private static string[] FolderNames(string directory) => Directory
        .GetDirectories(Path.Combine(directory, "entities"))
        .Select(path => JsonColdStoreNameEncoder.DecodePathSegment(Path.GetFileName(path)))
        .Order(StringComparer.Ordinal)
        .ToArray();

    // As a store written by an earlier version has it.
    private static string NameFolderByTheFullName(string directory, Type argument)
    {
        var full = typeof(Box<>).MakeGenericType(argument).FullName!;
        var folder = Assert.Single(Directory.GetDirectories(Path.Combine(directory, "entities")));
        if (folder != FolderPath(directory, full))
            Directory.Move(folder, FolderPath(directory, full));
        return full;
    }

    private static void Configure(JsonColdStoreOptionsBuilder store) => store
        .UseFsyncOnWrite(false)
        .UseFullScanPolicy(JsonColdStoreScanPolicy.AllowSilentScans);

    private sealed class Box<T>
    {
        public int Id { get; set; }
    }

    private sealed class Plain
    {
        public int Id { get; set; }
    }

    private sealed class BoxContext<T>(string directory, List<string>? warnings) : DbContext
    {
        protected override void OnConfiguring(DbContextOptionsBuilder options)
        {
            options.UseJsonColdStoreDatabase(directory, Configure);
            if (warnings is not null)
                options.LogTo(warnings.Add, LogLevel.Warning);
        }

        protected override void OnModelCreating(ModelBuilder modelBuilder) =>
            modelBuilder.Entity<Box<T>>().Property(box => box.Id).ValueGeneratedNever();
    }

    private sealed class PlainContext(string directory) : DbContext
    {
        protected override void OnConfiguring(DbContextOptionsBuilder options) =>
            options.UseJsonColdStoreDatabase(directory, Configure);

        protected override void OnModelCreating(ModelBuilder modelBuilder) =>
            modelBuilder.Entity<Plain>().Property(plain => plain.Id).ValueGeneratedNever();
    }
}
