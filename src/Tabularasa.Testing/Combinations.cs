using System.Globalization;
using System.Text;

namespace Tabularasa.Testing;

/// <summary>
/// Sends every combination of input values through a function and formats outputs (or thrown exceptions)
/// as a deterministic table ready for <see cref="Golden.Check(string?, string?, bool, string, string, string)" />.
/// </summary>
public static class Combinations
{
    public static string Run<T1, TResult>(IEnumerable<T1> values1, Func<T1, TResult> evaluate)
    {
        ArgumentNullException.ThrowIfNull(values1);
        ArgumentNullException.ThrowIfNull(evaluate);

        var list1 = Materialize(values1, nameof(values1));
        var rows = new List<string[]>(list1.Length);
        foreach (var v1 in list1)
        {
            rows.Add([ValueFormat.AsCell(v1), EvaluateCell(() => evaluate(v1))]);
        }

        return FormatTable(["Input", "Result"], rows);
    }

    public static string Run<T1, T2, TResult>(
        IEnumerable<T1> values1, IEnumerable<T2> values2, Func<T1, T2, TResult> evaluate)
    {
        ArgumentNullException.ThrowIfNull(values1);
        ArgumentNullException.ThrowIfNull(values2);
        ArgumentNullException.ThrowIfNull(evaluate);

        var list1 = Materialize(values1, nameof(values1));
        var list2 = Materialize(values2, nameof(values2));
        var rows = new List<string[]>(list1.Length * list2.Length);

        foreach (var v1 in list1)
        {
            foreach (var v2 in list2)
            {
                rows.Add([ValueFormat.AsCell(v1), ValueFormat.AsCell(v2), EvaluateCell(() => evaluate(v1, v2))]);
            }
        }

        return FormatTable(Headers(2), rows);
    }

    public static string Run<T1, T2, T3, TResult>(
        IEnumerable<T1> values1, IEnumerable<T2> values2, IEnumerable<T3> values3, Func<T1, T2, T3, TResult> evaluate)
    {
        ArgumentNullException.ThrowIfNull(values1);
        ArgumentNullException.ThrowIfNull(values2);
        ArgumentNullException.ThrowIfNull(values3);
        ArgumentNullException.ThrowIfNull(evaluate);

        var list1 = Materialize(values1, nameof(values1));
        var list2 = Materialize(values2, nameof(values2));
        var list3 = Materialize(values3, nameof(values3));
        var rows = new List<string[]>(list1.Length * list2.Length * list3.Length);

        foreach (var v1 in list1)
        {
            foreach (var v2 in list2)
            {
                foreach (var v3 in list3)
                {
                    rows.Add([
                        ValueFormat.AsCell(v1),
                        ValueFormat.AsCell(v2),
                        ValueFormat.AsCell(v3),
                        EvaluateCell(() => evaluate(v1, v2, v3)),
                    ]);
                }
            }
        }

        return FormatTable(Headers(3), rows);
    }

    public static string Run<T1, T2, T3, T4, TResult>(
        IEnumerable<T1> values1,
        IEnumerable<T2> values2,
        IEnumerable<T3> values3,
        IEnumerable<T4> values4,
        Func<T1, T2, T3, T4, TResult> evaluate)
    {
        ArgumentNullException.ThrowIfNull(values1);
        ArgumentNullException.ThrowIfNull(values2);
        ArgumentNullException.ThrowIfNull(values3);
        ArgumentNullException.ThrowIfNull(values4);
        ArgumentNullException.ThrowIfNull(evaluate);

        var list1 = Materialize(values1, nameof(values1));
        var list2 = Materialize(values2, nameof(values2));
        var list3 = Materialize(values3, nameof(values3));
        var list4 = Materialize(values4, nameof(values4));
        var rows = new List<string[]>(list1.Length * list2.Length * list3.Length * list4.Length);

        foreach (var v1 in list1)
        {
            foreach (var v2 in list2)
            {
                foreach (var v3 in list3)
                {
                    foreach (var v4 in list4)
                    {
                        rows.Add([
                            ValueFormat.AsCell(v1),
                            ValueFormat.AsCell(v2),
                            ValueFormat.AsCell(v3),
                            ValueFormat.AsCell(v4),
                            EvaluateCell(() => evaluate(v1, v2, v3, v4)),
                        ]);
                    }
                }
            }
        }

        return FormatTable(Headers(4), rows);
    }

    private static T[] Materialize<T>(IEnumerable<T> values, string paramName)
    {
        var items = values as T[] ?? [.. values];
        if (items.Length == 0)
        {
            throw new ArgumentException("Input sequence must not be empty.", paramName);
        }

        return items;
    }

    private static string EvaluateCell<TResult>(Func<TResult> call)
    {
        try
        {
            return ValueFormat.AsCell(call());
        }
        catch (Exception exception)
        {
            return ValueFormat.FormatException(exception);
        }
    }

    private static string[] Headers(int inputCount)
    {
        var headers = new string[inputCount + 1];
        for (var i = 0; i < inputCount; i++)
        {
            headers[i] = string.Create(CultureInfo.InvariantCulture, $"Input {i + 1}");
        }

        headers[inputCount] = "Result";
        return headers;
    }

    private static string FormatTable(string[] headers, List<string[]> rows)
    {
        var lastColumn = headers.Length - 1;
        var widths = new int[headers.Length];
        for (var col = 0; col < headers.Length; col++)
        {
            widths[col] = headers[col].Length;
        }

        var escapedRows = new string[rows.Count][];
        for (var rowIndex = 0; rowIndex < rows.Count; rowIndex++)
        {
            var cells = new string[headers.Length];
            for (var col = 0; col < headers.Length; col++)
            {
                var cell = ValueFormat.EscapeTableCell(rows[rowIndex][col]);
                cells[col] = cell;
                // Do not pad the rightmost Result column: one long error message must not re-pad every row in a diff.
                if (col < lastColumn && cell.Length > widths[col])
                {
                    widths[col] = cell.Length;
                }
            }

            escapedRows[rowIndex] = cells;
        }

        var builder = new StringBuilder();
        AppendRow(builder, headers, widths);
        AppendSeparator(builder, widths);
        foreach (var row in escapedRows)
        {
            AppendRow(builder, row, widths);
        }

        return builder.ToString();
    }

    private static void AppendRow(StringBuilder builder, string[] cells, int[] widths)
    {
        var lastColumn = cells.Length - 1;
        builder.Append('|');
        for (var col = 0; col < cells.Length; col++)
        {
            builder.Append(' ');
            builder.Append(col < lastColumn ? cells[col].PadRight(widths[col]) : cells[col]);
            builder.Append(" |");
        }

        builder.Append('\n');
    }

    private static void AppendSeparator(StringBuilder builder, int[] widths)
    {
        builder.Append('|');
        for (var col = 0; col < widths.Length; col++)
        {
            builder.Append(' ');
            builder.Append('-', widths[col]);
            builder.Append(" |");
        }

        builder.Append('\n');
    }
}
