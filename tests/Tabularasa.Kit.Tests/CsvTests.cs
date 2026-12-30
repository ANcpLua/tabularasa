namespace Tabularasa.Kit.Tests;

[TestClass]
public sealed class CsvTests
{
    public TestContext TestContext { get; set; } = null!;

    // Fails if the parser splits by ReadLine (breaking quoted newlines), drops escaped quotes, or loses trailing empty fields.
    [TestMethod]
    public async Task Read_AndReadAsync_HandleRfc4180CommaAndSemicolonRules()
    {
        const string semicolonCsv = "Name;Note;Amount\r\n\"A;B\";\"Line1\r\nLine2\";\"1,50\"\r\n\"He said \"\"hi\"\"\";\"\";\r\n";
        string[][] expected =
        [
            ["Name", "Note", "Amount"],
            ["A;B", "Line1\r\nLine2", "1,50"],
            ["He said \"hi\"", "", ""],
        ];

        var syncRows = Csv.Read(new StringReader(semicolonCsv), ';').ToArray();
        var asyncRows = await ReadAllAsync(new StringReader(semicolonCsv), ';');

        AssertRowsEqual(expected, syncRows);
        AssertRowsEqual(expected, asyncRows);

        const string commaCsv = "a,b,\n\"\"\"\",2,3";
        AssertRowsEqual([["a", "b", ""], ["\"", "2", "3"]], [.. Csv.Read(new StringReader(commaCsv))]);
    }

    // Bug caught: an empty field in the middle or at the very end that is lost, so that every column behind it moves.
    [TestMethod]
    [DataRow("\n")]
    [DataRow("\r\n")]
    public void Read_KeepsEmptyFieldsWithEveryLineEnd(string lineEnd)
    {
        var csv = string.Join(lineEnd, "a,,c", ",b,\"c\"", "a,b,");

        AssertRowsEqual([["a", "", "c"], ["", "b", "c"], ["a", "b", ""]], [.. Csv.Read(new StringReader(csv))]);
    }

    // Fails if a leading UTF BOM sticks to the first header cell or produces a fake row on a BOM-only stream.
    [TestMethod]
    public async Task Read_AndReadAsync_StripLeadingBom()
    {
        const string withBom = "\uFEFF\"Code\";\"Title\"\r\n\"A-1\";\"First\"";

        var syncRows = Csv.Read(new StringReader(withBom), ';').ToArray();
        var asyncRows = await ReadAllAsync(new StringReader(withBom), ';');

        AssertRowsEqual([["Code", "Title"], ["A-1", "First"]], syncRows);
        AssertRowsEqual([["Code", "Title"], ["A-1", "First"]], asyncRows);
        Assert.IsEmpty(Csv.Read(new StringReader("\uFEFF")).ToArray());
        Assert.IsEmpty(await ReadAllAsync(new StringReader("\uFEFF"), ','));
    }

    // Fails if the reader buffers the entire stream up front or breaks when \r\n or "" splits across read chunks.
    [TestMethod]
    public async Task Read_StreamsIncrementallyAndSurvivesChunkBoundaries()
    {
        const string content = "\"a\"\"b\";\"line1\r\nline2\"\r\n" + "row2;val2\r\n" + "row3;val3\r\n";

        // 1-char chunks force every \r\n and "" pair to cross a read-buffer boundary.
        var fullReader = new OneCharTextReader(content);
        var allRows = await ReadAllAsync(fullReader, ';');
        AssertRowsEqual([["a\"b", "line1\r\nline2"], ["row2", "val2"], ["row3", "val3"]], allRows);

        // Stopping after row 1 must not consume the remaining rows from the underlying reader.
        var lazyReader = new OneCharTextReader("first;row\r\n" + new string('x', 20_000));
        string[]? firstRow = null;
        await foreach (var row in Csv.ReadAsync(lazyReader, ';', TestContext.CancellationToken))
        {
            firstRow = row;
            break;
        }

        Assert.AreSequenceEqual(["first", "row"], firstRow!);
        Assert.IsLessThan(100, lazyReader.CharsRead);
    }

    // Fails if truncated or corrupted quotes are silently accepted instead of throwing FormatException with the row number.
    [TestMethod]
    [DataRow("ok,1\r\n\"unclosed,2")]
    [DataRow("ok,1\r\nmid\"quote,2")]
    [DataRow("ok,1\r\n\"closed\"extra,2")]
    public void Read_RejectsMalformedQuotesWithRowNumber(string badCsv)
    {
        var ex = Assert.ThrowsExactly<FormatException>(() => _ = Csv.Read(new StringReader(badCsv)).ToArray());

        Assert.Contains("Row 2", ex.Message);
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => Csv.Read(new StringReader(""), '"'));
    }

    private async Task<string[][]> ReadAllAsync(TextReader reader, char delimiter)
    {
        var rows = new List<string[]>();
        await foreach (var row in Csv.ReadAsync(reader, delimiter, TestContext.CancellationToken))
        {
            rows.Add(row);
        }

        return [.. rows];
    }

    private static void AssertRowsEqual(string[][] expected, string[][] actual)
    {
        Assert.HasCount(expected.Length, actual);
        for (var i = 0; i < expected.Length; i++)
        {
            Assert.AreSequenceEqual(expected[i], actual[i]);
        }
    }

    private sealed class OneCharTextReader(string text) : TextReader
    {
        private int _position;

        public int CharsRead => _position;

        public override int Read(char[] buffer, int index, int count)
        {
            if (_position >= text.Length || count <= 0)
            {
                return 0;
            }

            buffer[index] = text[_position++];
            return 1;
        }

        public override ValueTask<int> ReadAsync(Memory<char> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_position >= text.Length || buffer.IsEmpty)
            {
                return ValueTask.FromResult(0);
            }

            buffer.Span[0] = text[_position++];
            return ValueTask.FromResult(1);
        }
    }
}
