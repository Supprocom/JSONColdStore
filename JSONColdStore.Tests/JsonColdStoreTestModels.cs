using JSONColdStore.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;

namespace JSONColdStore.Tests;

internal static class JsonColdStoreTestModels
{
    // A model made the way an app's context makes it: with the provider's conventions and type mappings.
    internal static IModel Build(Action<ModelBuilder> configure)
    {
        var options = new DbContextOptionsBuilder<ConfiguredContext>()
            .UseJsonColdStoreDatabase(Path.Combine(Path.GetTempPath(), "jcs-model-" + Guid.NewGuid().ToString("N")))
            .EnableServiceProviderCaching(false)
            .ConfigureWarnings(warnings => warnings.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
            .Options;
        return new ConfiguredContext(options, configure).Model;
    }

    private sealed class ConfiguredContext(DbContextOptions<ConfiguredContext> options, Action<ModelBuilder> configure)
        : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder) => configure(modelBuilder);
    }

    // A descriptor reads entities through EF, so it needs a context. The context of the model made by a test.
    internal static JsonColdStoreModelDescriptor Descriptor(IModel model)
    {
        var options = new DbContextOptionsBuilder()
            .UseJsonColdStoreDatabase(Path.Combine(Path.GetTempPath(), "jcs-model-" + Guid.NewGuid().ToString("N")))
            .Options;
        var context = new DbContext(options);
        var runtime = model;
        return JsonColdStoreModelDescriptor.Create(context, runtime);
    }
}
