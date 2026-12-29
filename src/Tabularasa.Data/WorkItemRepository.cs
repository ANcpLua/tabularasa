using System.Globalization;
using Dapper;
using Tabularasa.Domain;

namespace Tabularasa.Data;

/// <summary>
/// Parameterized Raw SQL + Dapper repository. Zero Entity Framework, zero schema leaks into Domain.
/// </summary>
public sealed class WorkItemRepository : IWorkItemRepository
{
    private readonly IDbConnectionFactory _connectionFactory;

    public WorkItemRepository(IDbConnectionFactory connectionFactory)
    {
        ArgumentNullException.ThrowIfNull(connectionFactory);
        _connectionFactory = connectionFactory;
    }

    public async Task AddAsync(WorkItem item, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(item);

        const string sql = """
            INSERT INTO work_items (id, code, title, status, created_utc)
            VALUES (@Id, @Code, @Title, @Status, @CreatedUtc)
            """;

        await using var connection = await _connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await connection.ExecuteAsync(
            new CommandDefinition(
                sql,
                new
                {
                    Id = item.Id.ToString("D"),
                    item.Code,
                    item.Title,
                    Status = item.Status.ToString(),
                    CreatedUtc = item.CreatedUtc.ToString("O", CultureInfo.InvariantCulture),
                },
                cancellationToken: cancellationToken)).ConfigureAwait(false);
    }

    public async Task<WorkItem?> GetByCodeAsync(string code, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(code);

        const string sql = """
            SELECT
                id          AS Id,
                code        AS Code,
                title       AS Title,
                status      AS Status,
                created_utc AS CreatedUtc
            FROM work_items
            WHERE code = @Code
            """;

        await using var connection = await _connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var row = await connection.QuerySingleOrDefaultAsync<WorkItemRow>(
            new CommandDefinition(sql, new { Code = code.Trim() }, cancellationToken: cancellationToken))
            .ConfigureAwait(false);

        return row is null ? null : MapToDomain(row);
    }

    public async Task<IReadOnlyList<WorkItem>> ListByStatusAsync(
        WorkItemStatus status,
        CancellationToken cancellationToken = default)
    {
        const string sql = """
            SELECT
                id          AS Id,
                code        AS Code,
                title       AS Title,
                status      AS Status,
                created_utc AS CreatedUtc
            FROM work_items
            WHERE status = @Status
            ORDER BY created_utc ASC, code ASC
            """;

        await using var connection = await _connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var rows = await connection.QueryAsync<WorkItemRow>(
            new CommandDefinition(sql, new { Status = status.ToString() }, cancellationToken: cancellationToken))
            .ConfigureAwait(false);

        return rows.Select(MapToDomain).ToArray();
    }

    public async Task<bool> UpdateStatusAsync(Guid id, WorkItemStatus status, CancellationToken cancellationToken = default)
    {
        const string sql = """
            UPDATE work_items
            SET status = @Status
            WHERE id = @Id
            """;

        await using var connection = await _connectionFactory.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var affected = await connection.ExecuteAsync(
            new CommandDefinition(
                sql,
                new { Id = id.ToString("D"), Status = status.ToString() },
                cancellationToken: cancellationToken)).ConfigureAwait(false);

        return affected == 1;
    }

    private static WorkItem MapToDomain(WorkItemRow row) =>
        WorkItem.Rehydrate(
            Guid.Parse(row.Id),
            row.Code,
            row.Title,
            Enum.Parse<WorkItemStatus>(row.Status, ignoreCase: false),
            DateTimeOffset.Parse(row.CreatedUtc, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind));

    private sealed record WorkItemRow(string Id, string Code, string Title, string Status, string CreatedUtc);
}
