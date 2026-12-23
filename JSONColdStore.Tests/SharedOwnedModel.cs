using Microsoft.EntityFrameworkCore;

namespace JSONColdStore.Tests;

// The stores under Stores/owned-0.1.3-* were written by the published 0.1.3 with this model and Seed. The record
// folders carry these type names, so a renamed class or property makes those stores unreadable.
public static class SharedOwnedModel
{
    public class Mark { public string Text { get; set; } = ""; }

    // Owned twice by a parcel and once by a depot, with an owned type of its own.
    public class Place { public string City { get; set; } = ""; public Mark? Mark { get; set; } }

    // Owned in two collections.
    public class Stop { public int No { get; set; } public string Name { get; set; } = ""; }

    // Owned once.
    public class Label { public string Text { get; set; } = ""; }

    public class Extra { public int No { get; set; } public string Value { get; set; } = ""; }

    public class Tag { public int Id { get; set; } public string Name { get; set; } = ""; public List<Parcel> Parcels { get; set; } = new(); }

    public class Parcel
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
        public Place? From { get; set; }
        public Place? To { get; set; }
        public Label? Label { get; set; }
        public List<Stop> Stops { get; set; } = new();
        public List<Stop> Returns { get; set; } = new();
        public List<Extra> Extras { get; set; } = new();
        public List<Tag> Tags { get; set; } = new();
    }

    public class Depot { public int Id { get; set; } public Place? At { get; set; } }

    public sealed class Context(DbContextOptions options) : DbContext(options)
    {
        public DbSet<Parcel> Parcels => Set<Parcel>();
        public DbSet<Depot> Depots => Set<Depot>();
        public DbSet<Tag> Tags => Set<Tag>();
        public DbSet<Dictionary<string, object>> Bags => Set<Dictionary<string, object>>("Bag");

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Parcel>(parcel =>
            {
                parcel.Property(x => x.Id).ValueGeneratedNever();
                parcel.HasIndex(x => x.Name);
                parcel.OwnsOne(x => x.From, from =>
                {
                    from.HasIndex(place => place.City);
                    from.OwnsOne(place => place.Mark);
                });
                parcel.OwnsOne(x => x.To, to => to.OwnsOne(place => place.Mark));
                parcel.OwnsOne(x => x.Label);
                parcel.OwnsMany(x => x.Stops, stop => Many(stop));
                parcel.OwnsMany(x => x.Returns, stop => Many(stop));
                parcel.OwnsMany(x => x.Extras, extra =>
                {
                    extra.WithOwner().HasForeignKey("ParcelId");
                    extra.Property(x => x.No).ValueGeneratedNever();
                    extra.HasKey("ParcelId", "No");
                });
                parcel.HasMany(x => x.Tags).WithMany(x => x.Parcels).UsingEntity(join => join.HasIndex("TagsId"));
            });
            modelBuilder.Entity<Depot>(depot =>
            {
                depot.Property(x => x.Id).ValueGeneratedNever();
                depot.OwnsOne(x => x.At, at => at.OwnsOne(place => place.Mark));
            });
            modelBuilder.Entity<Tag>().Property(x => x.Id).ValueGeneratedNever();
            modelBuilder.SharedTypeEntity<Dictionary<string, object>>("Bag", bag =>
            {
                bag.IndexerProperty<int>("Id").ValueGeneratedNever();
                bag.IndexerProperty<string>("Colour");
                bag.HasKey("Id");
                bag.HasIndex("Colour");
            });
        }

        private static void Many(Microsoft.EntityFrameworkCore.Metadata.Builders.OwnedNavigationBuilder<Parcel, Stop> stop)
        {
            stop.WithOwner().HasForeignKey("ParcelId");
            stop.Property(x => x.No).ValueGeneratedNever();
            stop.HasKey("ParcelId", "No");
        }
    }

    private static Place NewPlace(string city) => new() { City = city, Mark = new Mark { Text = "mark " + city } };

    public static Parcel NewParcel(int id) => new()
    {
        Id = id,
        Name = "name" + id,
        From = NewPlace("from" + id),
        To = NewPlace("to" + id),
        Label = new Label { Text = "label" + id },
        Stops = { new Stop { No = 1, Name = "stop" + id } },
        Returns = { new Stop { No = 1, Name = "return" + id } },
        Extras = { new Extra { No = 1, Value = "extra" + id } },
    };

    public static void Seed(Context context)
    {
        var tag = new Tag { Id = 1, Name = "tag1" };
        var first = NewParcel(1);
        var second = NewParcel(2);
        first.Tags.Add(tag);
        second.Tags.Add(tag);
        context.AddRange(first, second);
        context.Add(new Depot { Id = 1, At = NewPlace("depot1") });
        context.Bags.Add(new Dictionary<string, object> { ["Id"] = 1, ["Colour"] = "red" });
        context.SaveChanges();
    }

    private static string Text(Place? place) => place is null ? "-" : $"{place.City}({place.Mark?.Text})";

    public static string Render(Context context)
    {
        var parcels = context.Parcels.Include(x => x.Tags).ToList().OrderBy(x => x.Id).Select(x =>
            $"P{x.Id} {x.Name} {Text(x.From)}>{Text(x.To)} {x.Label?.Text} "
            + $"[{string.Join(",", x.Stops.OrderBy(s => s.No).Select(s => s.No + s.Name))}]"
            + $"[{string.Join(",", x.Returns.OrderBy(s => s.No).Select(s => s.No + s.Name))}]"
            + $"[{string.Join(",", x.Extras.OrderBy(e => e.No).Select(e => e.No + e.Value))}]"
            + $"[{string.Join(",", x.Tags.Select(t => t.Name))}]");
        var depots = context.Depots.ToList().OrderBy(x => x.Id).Select(x => $"D{x.Id} {Text(x.At)}");
        return string.Join("; ", parcels.Concat(depots));
    }
}
