#pragma warning disable CS8618, CS8600, CS8601, CS8602, CS8604, CS8625, CS8629, CS8603
// In the global namespace on purpose: the storage folder of an entity is named after its full CLR name,
// and a generic one over Nullable<DateTimeOffset> is near the 255 character limit of a file name.
public class Row<T>
{
    public int Id { get; set; }

    public T V { get; set; } = default!;

    public bool Flag { get; set; }
}
