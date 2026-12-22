using System.Reflection;
using Microsoft.Extensions.Logging;

namespace JSONColdStore.Tests;

public sealed class JsonColdStoreEventIdTests
{
    [Fact]
    public void EveryEventTheLibraryLogsHasItsOwnId()
    {
        var events = typeof(JsonColdStoreOptions).Assembly.GetTypes()
            .Where(type => !type.ContainsGenericParameters)
            .SelectMany(type => type.GetFields(
                BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            .Where(field => field.FieldType == typeof(EventId))
            .Select(field => (EventId)field.GetValue(null)!)
            .ToArray();

        Assert.NotEmpty(events);
        Assert.Empty(events.GroupBy(logged => logged.Id)
            .Where(group => group.Count() > 1)
            .Select(group => $"{group.Key}: {string.Join(", ", group.Select(logged => logged.Name))}"));
    }
}
