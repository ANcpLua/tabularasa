using Tabularasa.Client;
using Tabularasa.Client.Models;
using Tabularasa.Kit;

namespace Tabularasa.Web;

/// <summary>Holds all state and API calls of the WorkItems page so the Razor component stays free of logic and testable without a browser.</summary>
public sealed class WorkItemsPageModel(TabularasaClient client)
{
    public const int DefaultPageSize = 10;

    private static readonly IReadOnlyDictionary<string, string[]> s_emptyFields =
        new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);

    private readonly TabularasaClient _client = client ?? throw new ArgumentNullException(nameof(client));
    private int _pageSize = DefaultPageSize;

    public IReadOnlyList<WorkItemDto> Items { get; private set; } = [];

    public long TotalCount { get; private set; }

    public int Page { get; private set; } = 1;

    public int PageSize
    {
        get => _pageSize;
        init
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(value, nameof(PageSize));
            _pageSize = value;
        }
    }

    public int TotalPages => TotalCount <= 0 ? 1 : (int)((TotalCount + PageSize - 1) / PageSize);

    public bool HasPreviousPage => Page > 1;

    public bool HasNextPage => Page < TotalPages;

    public string SearchText { get; set; } = "";

    public WorkItemStatusDto? StatusFilter { get; set; }

    public string NewCode { get; set; } = "";

    public string NewTitle { get; set; } = "";

    public bool IsBusy { get; private set; }

    public string? ErrorMessage { get; private set; }

    public bool ChangedMeanwhile { get; private set; }

    public IReadOnlyDictionary<string, string[]> FieldErrors { get; private set; } = s_emptyFields;

    public IReadOnlyList<string> ErrorsFor(string field) =>
        FieldErrors.TryGetValue(field, out var messages) ? messages : [];

    public static IReadOnlyList<WorkItemStatusDto> NextStatuses(WorkItemStatusDto? current) => current switch
    {
        WorkItemStatusDto.Open => [WorkItemStatusDto.InProgress, WorkItemStatusDto.Done],
        WorkItemStatusDto.InProgress => [WorkItemStatusDto.Open, WorkItemStatusDto.Done],
        WorkItemStatusDto.Done => [WorkItemStatusDto.InProgress],
        _ => [],
    };

    public static string StatusLabel(WorkItemStatusDto? status) => status switch
    {
        WorkItemStatusDto.Open => "Offen",
        WorkItemStatusDto.InProgress => "In Arbeit",
        WorkItemStatusDto.Done => "Erledigt",
        _ => "Unbekannt",
    };

    public Task LoadAsync(CancellationToken cancellationToken = default) => RunAsync(
        () => LoadCoreAsync(Page, cancellationToken),
        cancellationToken);

    public Task SearchAsync(CancellationToken cancellationToken = default) => RunAsync(
        // A new filter can have fewer pages than the current one, so always start on page 1.
        () => LoadCoreAsync(1, cancellationToken),
        cancellationToken);

    public Task ResetSearchAsync(CancellationToken cancellationToken = default) => RunAsync(
        () =>
        {
            SearchText = "";
            StatusFilter = null;
            return LoadCoreAsync(1, cancellationToken);
        },
        cancellationToken);

    public Task GoToPageAsync(int pageNumber, CancellationToken cancellationToken = default)
    {
        if (IsBusy || pageNumber < 1 || pageNumber > TotalPages || pageNumber == Page)
        {
            return Task.CompletedTask;
        }

        return RunAsync(() => LoadCoreAsync(pageNumber, cancellationToken), cancellationToken);
    }

    public Task CreateAsync(CancellationToken cancellationToken = default) => RunAsync(
        async () =>
        {
            FieldErrors = s_emptyFields;
            var result = await _client.CallAsync(
                api => api.Api.WorkItems.PostAsync(
                    new CreateWorkItemRequest { Code = NewCode, Title = NewTitle },
                    cancellationToken: cancellationToken)).ConfigureAwait(false);

            if (result is Result<WorkItemDto>.Failure failed)
            {
                ApplyCreateError(failed.Error);
                return;
            }

            NewCode = "";
            NewTitle = "";
            await LoadCoreAsync(Page, cancellationToken).ConfigureAwait(false);
        },
        cancellationToken);

    public Task ChangeStatusAsync(
        WorkItemDto item, WorkItemStatusDto newStatus, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (item.Id is not { } id || item.Version is not { } version)
        {
            return Task.CompletedTask;
        }

        return RunAsync(async () =>
        {
            var result = await _client.CallAsync(
                api => api.Api.WorkItems[id].Status.PutAsync(
                    new ChangeWorkItemStatusRequest { Status = newStatus, ExpectedVersion = version },
                    cancellationToken: cancellationToken)).ConfigureAwait(false);

            if (result is Result<WorkItemDto>.Failure failed)
            {
                ApplyError(failed.Error);
                return;
            }

            var updated = ((Result<WorkItemDto>.Success)result).Value;
            if (StatusFilter is not null)
            {
                await LoadCoreAsync(Page, cancellationToken).ConfigureAwait(false);
                return;
            }

            // Keep the returned item so its incremented Version is used on the next status change.
            Items = [.. Items.Select(existing => existing.Id == updated.Id ? updated : existing)];
        }, cancellationToken);
    }

    /// <summary>One thing at a time: a double click sends once. When the page is closed meanwhile, nobody waits for the answer.</summary>
    private async Task RunAsync(Func<Task> action, CancellationToken cancellationToken)
    {
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        ErrorMessage = null;
        ChangedMeanwhile = false;
        try
        {
            await action().ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task LoadCoreAsync(int requestedPage, CancellationToken cancellationToken)
    {
        var result = await FetchPageAsync(requestedPage, cancellationToken).ConfigureAwait(false);
        if (result is Result<WorkItemPageDto>.Failure failed)
        {
            ApplyError(failed.Error);
            return;
        }

        ApplyPage(((Result<WorkItemPageDto>.Success)result).Value, requestedPage);

        // If the last row on this page disappeared under a filter, step back to the last non-empty page.
        if (Items.Count > 0 || TotalCount <= 0 || Page <= TotalPages)
        {
            return;
        }

        var fallbackPage = TotalPages;
        var adjusted = await FetchPageAsync(fallbackPage, cancellationToken).ConfigureAwait(false);
        if (adjusted is Result<WorkItemPageDto>.Failure retryFailed)
        {
            ApplyError(retryFailed.Error);
            return;
        }

        ApplyPage(((Result<WorkItemPageDto>.Success)adjusted).Value, fallbackPage);
    }

    private Task<Result<WorkItemPageDto>> FetchPageAsync(int pageNumber, CancellationToken cancellationToken) =>
        _client.CallAsync(api => api.Api.WorkItems.GetAsync(
            request =>
            {
                request.QueryParameters.Page = pageNumber;
                request.QueryParameters.PageSize = PageSize;
                request.QueryParameters.Status = StatusFilter;
                request.QueryParameters.Text = string.IsNullOrWhiteSpace(SearchText) ? null : SearchText.Trim();
            },
            cancellationToken));

    private void ApplyPage(WorkItemPageDto page, int requestedPage)
    {
        Items = page.Items ?? [];
        TotalCount = page.TotalCount ?? Items.Count;
        Page = page.Page is > 0 ? page.Page.Value : requestedPage;
    }

    private void ApplyCreateError(AppError error)
    {
        if (error.Kind == ErrorKind.Validation && error.Fields.Count > 0)
        {
            FieldErrors = new Dictionary<string, string[]>(error.Fields, StringComparer.OrdinalIgnoreCase);
            ErrorMessage = "Bitte die markierten Felder prüfen.";
            return;
        }

        if (error.Code == "work_item.code_taken")
        {
            const string message = "Diese Nummer ist bereits vergeben.";
            FieldErrors = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
            {
                ["Code"] = [message],
            };
            ErrorMessage = message;
            return;
        }

        ApplyError(error);
    }

    private void ApplyError(AppError error)
    {
        ChangedMeanwhile = error.Kind == ErrorKind.Conflict && error.Code == "work_item.changed_meanwhile";
        ErrorMessage = error.Code switch
        {
            "work_item.changed_meanwhile" => "Der Eintrag wurde inzwischen geändert. Bitte neu laden.",
            "work_item.code_taken" => "Diese Nummer ist bereits vergeben.",
            "work_item.status_not_allowed" => "Dieser Statuswechsel ist nicht erlaubt.",
            "work_item.not_found" => "Der Eintrag wurde nicht mehr gefunden. Bitte neu laden.",
            "unauthorized" => "Anmeldung erforderlich.",
            "forbidden" => "Keine Berechtigung für diese Aktion.",
            _ => error.Message,
        };
    }
}
