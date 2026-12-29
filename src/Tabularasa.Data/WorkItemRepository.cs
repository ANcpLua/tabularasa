using System.Data;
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
        FROM work_items
        """;

    public async Task<bool> TryAddAsync(WorkItem item, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        const string sql = """
            INSERT INTO work_items (id, code, title, status, created_utc, version)
            VALUES (@Id, @Code, @Title, @Status, @CreatedUtc, @Version)
            """;

        await using var lease = await connections.AcquireConnectionAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await lease.Connection.ExecuteAsync(
                new CommandDefinition(sql, ToRow(item), transaction: lease.Transaction, cancellationToken: cancellationToken))
                .ConfigureAwait(false);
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

        var (whereClause, parameters) = BuildSearchQuery(filter, page, connections.Dialect);
        var countSql = BuildCountSql(whereClause);
        var pageSql = BuildPageSql(whereClause, connections.Dialect);

        await using var lease = await connections.AcquireConnectionAsync(cancellationToken).ConfigureAwait(false);
        var total = await lease.Connection.ExecuteScalarAsync<long>(
            new CommandDefinition(countSql, parameters, transaction: lease.Transaction, cancellationToken: cancellationToken))
            .ConfigureAwait(false);
        var rows = await lease.Connection.QueryAsync<Row>(
            new CommandDefinition(pageSql, parameters, transaction: lease.Transaction, cancellationToken: cancellationToken))
            .ConfigureAwait(false);

        return new Page<WorkItem>([.. rows.Select(ToDomain)], total, page);
    }

    public async Task<bool> TryUpdateAsync(WorkItem item, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        const string sql = """
            UPDATE work_items
            SET title = @Title, status = @Status, version = @Version
            WHERE id = @Id AND version = @Version - 1
            """;

        return await ExecuteAsync(sql, ToRow(item), cancellationToken).ConfigureAwait(false) == 1;
    }

    public async Task<bool> DeleteAsync(Guid id, CancellationToken cancellationToken = default) =>
        await ExecuteAsync("DELETE FROM work_items WHERE id = @Id", new { Id = id.ToString("D") }, cancellationToken)
            .ConfigureAwait(false) == 1;

    internal static (string WhereClause, DynamicParameters Parameters) BuildSearchQuery(
        WorkItemFilter filter, PageRequest page, SqlDialect dialect)
    {
        var conditions = new List<string>(2);
        var parameters = new DynamicParameters();
        parameters.Add("Offset", page.Offset, DbType.Int64);
        parameters.Add("Size", page.Size, DbType.Int32);

        if (filter.Status is { } status)
        {
            conditions.Add("status = @Status");
            parameters.Add("Status", status.ToString(), DbType.String);
        }

        if (!string.IsNullOrWhiteSpace(filter.Text))
        {
            var like = SqlText.Like(dialect);
            conditions.Add($"(code {like} @Text ESCAPE '\\' OR title {like} @Text ESCAPE '\\')");
            parameters.Add("Text", SqlText.Contains(filter.Text.Trim()), DbType.String);
        }

        var whereClause = conditions.Count == 0 ? "" : $"WHERE {string.Join(" AND ", conditions)}";
        return (whereClause, parameters);
    }

    internal static string BuildCountSql(string whereClause) =>
        string.IsNullOrEmpty(whereClause)
            ? "SELECT COUNT(*) FROM work_items"
            : $"SELECT COUNT(*) FROM work_items {whereClause}";

    internal static string BuildPageSql(string whereClause, SqlDialect dialect) =>
        string.IsNullOrEmpty(whereClause)
            ? $"{SelectColumns} ORDER BY created_utc, code {SqlText.Page(dialect)}"
            : $"{SelectColumns} {whereClause} ORDER BY created_utc, code {SqlText.Page(dialect)}";

    private async Task<int> ExecuteAsync(string sql, object parameters, CancellationToken cancellationToken)
    {
        await using var lease = await connections.AcquireConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await lease.Connection.ExecuteAsync(
            new CommandDefinition(sql, parameters, transaction: lease.Transaction, cancellationToken: cancellationToken))
            .ConfigureAwait(false);
    }

    private async Task<WorkItem?> FindAsync(string sql, string key, CancellationToken cancellationToken)
    {
        await using var lease = await connections.AcquireConnectionAsync(cancellationToken).ConfigureAwait(false);
        var row = await lease.Connection.QuerySingleOrDefaultAsync<Row>(
            new CommandDefinition(sql, new { Key = key }, transaction: lease.Transaction, cancellationToken: cancellationToken))
            .ConfigureAwait(false);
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
