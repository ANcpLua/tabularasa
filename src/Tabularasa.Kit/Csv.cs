using System.Runtime.CompilerServices;
using System.Text;

namespace Tabularasa.Kit;

/// <summary>Streams RFC 4180 CSV rows without holding the whole file in memory.</summary>
public static class Csv
{
    private const int BufferSize = 4096;

    /// <summary>Reads CSV rows synchronously from <paramref name="reader" />, stripping a leading UTF BOM if present.</summary>
    public static IEnumerable<string[]> Read(TextReader reader, char delimiter = ',')
    {
        ArgumentNullException.ThrowIfNull(reader);
        ValidateDelimiter(delimiter);

        return Core(reader, delimiter);

        static IEnumerable<string[]> Core(TextReader reader, char delimiter)
        {
            var parser = new Parser(delimiter);
            var buffer = new char[BufferSize];
            int count;
            while ((count = reader.Read(buffer, 0, buffer.Length)) > 0)
            {
                parser.Feed(buffer.AsSpan(0, count));
                while (parser.TryDequeueRow(out var row))
                {
                    yield return row;
                }
            }

            parser.Finish();
            while (parser.TryDequeueRow(out var row))
            {
                yield return row;
            }
        }
    }

    /// <summary>Reads CSV rows asynchronously from <paramref name="reader" />, stripping a leading UTF BOM if present.</summary>
    public static IAsyncEnumerable<string[]> ReadAsync(
        TextReader reader, char delimiter = ',', CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ValidateDelimiter(delimiter);

        return CoreAsync(reader, delimiter, cancellationToken);

        static async IAsyncEnumerable<string[]> CoreAsync(
            TextReader reader,
            char delimiter,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            var parser = new Parser(delimiter);
            var buffer = new char[BufferSize];
            while (true)
            {
                var count = await reader.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
                if (count == 0)
                {
                    break;
                }

                parser.Feed(buffer.AsSpan(0, count));
                while (parser.TryDequeueRow(out var row))
                {
                    yield return row;
                }
            }

            parser.Finish();
            while (parser.TryDequeueRow(out var row))
            {
                yield return row;
            }
        }
    }

    private static void ValidateDelimiter(char delimiter)
    {
        if (delimiter is '"' or '\r' or '\n')
        {
            throw new ArgumentOutOfRangeException(
                nameof(delimiter), delimiter, "Delimiter cannot be a quote or line break.");
        }
    }

    private enum State
    {
        StartOfRow,
        AfterCarriageReturn,
        StartOfField,
        InUnquotedField,
        InQuotedField,
        AfterClosingQuote,
    }

    private sealed class Parser(char delimiter)
    {
        private readonly StringBuilder _field = new();
        private readonly List<string> _row = [];
        private readonly Queue<string[]> _completed = new();
        private State _state = State.StartOfRow;
        private bool _atStartOfStream = true;
        private long _rowNumber = 1;

        public void Feed(ReadOnlySpan<char> chunk)
        {
            var index = 0;
            if (_atStartOfStream && !chunk.IsEmpty)
            {
                _atStartOfStream = false;
                if (chunk[0] == '\uFEFF')
                {
                    index = 1;
                }
            }

            for (; index < chunk.Length; index++)
            {
                ProcessChar(chunk[index]);
            }
        }

        public void Finish()
        {
            switch (_state)
            {
                case State.StartOfRow:
                case State.AfterCarriageReturn:
                    return;
                case State.StartOfField:
                    _row.Add(string.Empty);
                    EmitRow();
                    return;
                case State.InUnquotedField:
                case State.AfterClosingQuote:
                    FinishField();
                    EmitRow();
                    return;
                case State.InQuotedField:
                    throw new FormatException($"Row {_rowNumber}: unterminated quoted field.");
            }
        }

        public bool TryDequeueRow(out string[] row) => _completed.TryDequeue(out row!);

        private void ProcessChar(char c)
        {
            if (_state == State.AfterCarriageReturn)
            {
                _state = State.StartOfRow;
                if (c == '\n')
                {
                    return;
                }
            }

            switch (_state)
            {
                case State.StartOfRow:
                case State.StartOfField:
                    HandleFieldStart(c);
                    break;
                case State.InUnquotedField:
                    HandleUnquoted(c);
                    break;
                case State.InQuotedField:
                    if (c == '"')
                    {
                        _state = State.AfterClosingQuote;
                    }
                    else
                    {
                        _field.Append(c);
                    }

                    break;
                case State.AfterClosingQuote:
                    HandleAfterClosingQuote(c);
                    break;
            }
        }

        private void HandleFieldStart(char c)
        {
            if (c == '"')
            {
                _state = State.InQuotedField;
                return;
            }

            if (c == delimiter)
            {
                _row.Add(string.Empty);
                _state = State.StartOfField;
                return;
            }

            if (c == '\r')
            {
                _row.Add(string.Empty);
                EmitRow();
                _state = State.AfterCarriageReturn;
                return;
            }

            if (c == '\n')
            {
                _row.Add(string.Empty);
                EmitRow();
                _state = State.StartOfRow;
                return;
            }

            _field.Append(c);
            _state = State.InUnquotedField;
        }

        private void HandleUnquoted(char c)
        {
            if (c == delimiter)
            {
                FinishField();
                _state = State.StartOfField;
                return;
            }

            if (c == '\r')
            {
                FinishField();
                EmitRow();
                _state = State.AfterCarriageReturn;
                return;
            }

            if (c == '\n')
            {
                FinishField();
                EmitRow();
                _state = State.StartOfRow;
                return;
            }

            if (c == '"')
            {
                throw new FormatException($"Row {_rowNumber}: unexpected quote inside unquoted field.");
            }

            _field.Append(c);
        }

        private void HandleAfterClosingQuote(char c)
        {
            if (c == '"')
            {
                _field.Append('"');
                _state = State.InQuotedField;
                return;
            }

            if (c == delimiter)
            {
                FinishField();
                _state = State.StartOfField;
                return;
            }

            if (c == '\r')
            {
                FinishField();
                EmitRow();
                _state = State.AfterCarriageReturn;
                return;
            }

            if (c == '\n')
            {
                FinishField();
                EmitRow();
                _state = State.StartOfRow;
                return;
            }

            throw new FormatException($"Row {_rowNumber}: unexpected character '{c}' after closing quote.");
        }

        private void FinishField()
        {
            _row.Add(_field.ToString());
            _field.Clear();
        }

        private void EmitRow()
        {
            _completed.Enqueue([.. _row]);
            _row.Clear();
            _rowNumber++;
        }
    }
}
