namespace Tabularasa.Kit;

/// <summary>Which part of a list is wanted. Numbers outside the limits are moved to the nearest allowed one.</summary>
public sealed record PageRequest
{
    public const int DefaultSize = 50;
    public const int MaxSize = 500;

    public PageRequest(int number = 1, int size = DefaultSize)
    {
        Number = Math.Max(1, number);
        Size = Math.Clamp(size, 1, MaxSize);
    }

    public int Number { get; }

    public int Size { get; }

    public long Offset => (Number - 1L) * Size;
}

/// <summary>One page of a list, and how many entries the whole list has.</summary>
public sealed record Page<T>(IReadOnlyList<T> Items, long TotalCount, PageRequest Request)
{
    public Page<TOut> Map<TOut>(Func<T, TOut> map) => new([.. Items.Select(map)], TotalCount, Request);
}
