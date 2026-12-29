using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Tabularasa.Api.Infrastructure;
using Tabularasa.Api.Mapping;
using Tabularasa.Application;
using Tabularasa.Contracts;
using Tabularasa.Domain;
using Tabularasa.Kit;

namespace Tabularasa.Api.Controllers;

/// <summary>HTTP in, HTTP out. What is allowed is decided in the service.</summary>
[ApiController]
[Route(ApiRoutes.WorkItems)]
[ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized, "application/problem+json")]
public sealed class WorkItemsController(IWorkItemService workItems) : ControllerBase
{
    [HttpGet]
    [ProducesResponseType<WorkItemPageDto>(StatusCodes.Status200OK, "application/json")]
    [ProducesResponseType<ValidationProblemDetails>(StatusCodes.Status400BadRequest, "application/problem+json")]
    public async Task<ActionResult<WorkItemPageDto>> Search(
        [FromQuery] WorkItemStatusDto? status,
        [FromQuery] string? text,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = PageRequest.DefaultSize,
        CancellationToken cancellationToken = default)
    {
        var found = await workItems.SearchAsync(
            new WorkItemFilter(status?.ToDomain(), text), new PageRequest(page, pageSize), cancellationToken);
        return found.ToDto();
    }

    [HttpGet("{id:guid}")]
    [ProducesResponseType<WorkItemDto>(StatusCodes.Status200OK, "application/json")]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound, "application/problem+json")]
    public async Task<ActionResult<WorkItemDto>> Get(Guid id, CancellationToken cancellationToken)
    {
        var result = await workItems.GetAsync(id, cancellationToken);
        return result.Match<ActionResult<WorkItemDto>>(static item => item.ToDto(), error => this.ToActionResult(error));
    }

    [HttpPost]
    [ProducesResponseType<WorkItemDto>(StatusCodes.Status201Created, "application/json")]
    [ProducesResponseType<ValidationProblemDetails>(StatusCodes.Status400BadRequest, "application/problem+json")]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict, "application/problem+json")]
    public async Task<ActionResult<WorkItemDto>> Create(CreateWorkItemRequest request, CancellationToken cancellationToken)
    {
        var result = await workItems.CreateAsync(request.Code, request.Title, cancellationToken);
        return result.Match<ActionResult<WorkItemDto>>(
            item => CreatedAtAction(nameof(Get), new { id = item.Id }, item.ToDto()), error => this.ToActionResult(error));
    }

    [HttpPut("{id:guid}/status")]
    [ProducesResponseType<WorkItemDto>(StatusCodes.Status200OK, "application/json")]
    [ProducesResponseType<ValidationProblemDetails>(StatusCodes.Status400BadRequest, "application/problem+json")]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound, "application/problem+json")]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict, "application/problem+json")]
    public async Task<ActionResult<WorkItemDto>> ChangeStatus(
        Guid id, ChangeWorkItemStatusRequest request, CancellationToken cancellationToken)
    {
        var result = await workItems.ChangeStatusAsync(
            id, request.Status.ToDomain(), request.ExpectedVersion, cancellationToken);
        return result.Match<ActionResult<WorkItemDto>>(static item => item.ToDto(), error => this.ToActionResult(error));
    }

    [HttpDelete("{id:guid}")]
    [Authorize(Policy = AuthPolicies.DeleteWorkItems)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden, "application/problem+json")]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound, "application/problem+json")]
    public async Task<ActionResult> Delete(Guid id, CancellationToken cancellationToken)
    {
        var result = await workItems.DeleteAsync(id, cancellationToken);
        return result.Match<ActionResult>(_ => NoContent(), error => this.ToActionResult(error));
    }
}
