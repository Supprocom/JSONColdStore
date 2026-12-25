// A set is ten counter rows that always carry the same number, plus one added row named for that number.
internal static class Sets
{
    public const int CounterCount = 10;
    public const int SetSpan = 100_000;
    private const int AddedBase = 1000;

    public static int CounterId(int set, int index) => set * SetSpan + index;

    public static int AddedId(int set, int number) => set * SetSpan + AddedBase + number;
}
