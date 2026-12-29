using System.Data.Common;
using System.Globalization;
using Dapper;
using Tabularasa.Domain;
using Tabularasa.Kit;

namespace Tabularasa.Data;

/// <summary>Every statement is written out and takes parameters. Rows stay in here; callers get domain types.</summary>
public sealed class WorkItemRepository(IDbConnectionFactory connections) : IWorkItemRepository
{
    private const string SelectColumns = """
        SELECT id AS Id, code AS Code, title AS Title, status AS Status, created_utc AS CreatedUtc, version AS Version
        FROM "work_items"
        """;

    private const string WhereFilter = """
        WHERE (@Status IS NULL OR status = @Status)
          AND (@Text IS NULL OR code LIKE @Text ESCAPE '\' OR title LIKE @Text ESCAPE '\')
        """;

    public async Task<bool> TryAddAsync(WorkItem item, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        const string sql = """
            INSERT INTO "work_items" (id, code, title, status, created_utc, version)
            VALUES (@Id, @Code, @Title, @Status, @CreatedUtc, @Version)
            """;

        await using var connection = await connections.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await connection.ExecuteAsync(
                new CommandDefinition(sql, ToRow(item), cancellationToken: cancellationToken)).ConfigureAwait(false);
            return true;
        }
        catch (DbException exception) when (connections.IsUniqueViolation(exception))
        {
            return false;
        }
    }

    public Task<WorkItem?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default) =>
        FindAsync($"{SelectColumns} WHERE id = @Key", id.ToString("D"), cancellationToken);

    public Task<WorkItem?> GetByCodeAsync(string code, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(code);
        return FindAsync($"{SelectColumns} WHERE code = @Key", code.Trim(), cancellationToken);
    }

    public async Task<Page<WorkItem>> SearchAsync(
        WorkItemFilter filter, PageRequest page, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(filter);
        ArgumentNullException.ThrowIfNull(page);
        var parameters = new
        {
            Status = filter.Status?.ToString(),
            Text = string.IsNullOrWhiteSpace(filter.Text) ? null : SqlText.Contains(filter.Text.Trim()),
            page.Offset,
            page.Size,
        };

        await using var connection = await connections.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var total = await connection.ExecuteScalarAsync<long>(new CommandDefinition(
            $"SELECT COUNT(*) FROM \"work_items\" {WhereFilter}", parameters, cancellationToken: cancellationToken))
            .ConfigureAwait(false);
        var rows = await connection.QueryAsync<Row>(new CommandDefinition(
            $"{SelectColumns} {WhereFilter} ORDER BY created_utc, code {SqlText.Page(connections.Dialect)}",
            parameters, cancellationToken: cancellationToken)).ConfigureAwait(false);

        return new Page<WorkItem>([.. rows.Select(ToDomain)], total, page);
    }

    public async Task<bool> TryUpdateAsync(WorkItem item, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        const string sql = """
            UPDATE "work_items"
            SET title = @Title, status = @Status, version = @Version
            WHERE id = @Id AND version = @Version - 1
            """;

        return await ExecuteAsync(sql, ToRow(item), cancellationToken).ConfigureAwait(false) == 1;
    }

    public async Task<bool> DeleteAsync(Guid id, CancellationToken cancellationToken = default) =>
        await ExecuteAsync("DELETE FROM \"work_items\" WHERE id = @Id", new { Id = id.ToString("D") }, cancellationToken)
            .ConfigureAwait(false) == 1;

    private async Task<int> ExecuteAsync(string sql, object parameters, CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await connection.ExecuteAsync(new CommandDefinition(sql, parameters, cancellationToken: cancellationToken))
            .ConfigureAwait(false);
    }

    private async Task<WorkItem?> FindAsync(string sql, string key, CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var row = await connection.QuerySingleOrDefaultAsync<Row>(
            new CommandDefinition(sql, new { Key = key }, cancellationToken: cancellationToken)).ConfigureAwait(false);
        return row is null ? null : ToDomain(row);
    }

    private static Row ToRow(WorkItem item) => new()
    {
        Id = item.Id.ToString("D"),
        Code = item.Code,
        Title = item.Title,
        Status = item.Status.ToString(),
        CreatedUtc = item.CreatedUtc.ToString("O", CultureInfo.InvariantCulture),
        Version = item.Version,
    };

    private static WorkItem ToDomain(Row row) => WorkItem.Rehydrate(
        Guid.Parse(row.Id),
        row.Code,
        row.Title,
        Enum.Parse<WorkItemStatus>(row.Status),
        DateTimeOffset.Parse(row.CreatedUtc, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
        row.Version);

    // Properties and no constructor: databases disagree on whether an INT is an int or a long, and Dapper converts only here.
    private sealed class Row
    {
        public string Id { get; init; } = "";

        public string Code { get; init; } = "";

        public string Title { get; init; } = "";

        public string Status { get; init; } = "";

        public string CreatedUtc { get; init; } = "";

        public int Version { get; init; }
    }
}
