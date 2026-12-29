using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Tabularasa.Kit;

namespace Tabularasa.Api.Infrastructure;

internal static class ErrorResults
{
    /// <summary>The one place that says which HTTP status an expected failure has.</summary>
    public static ActionResult ToActionResult(this ControllerBase controller, AppError error) => error.Kind switch
    {
        ErrorKind.Validation => controller.ValidationProblem(ToModelState(error)),
        ErrorKind.NotFound => Problem(controller, error, StatusCodes.Status404NotFound),
        ErrorKind.Conflict => Problem(controller, error, StatusCodes.Status409Conflict),
        ErrorKind.Forbidden => Problem(controller, error, StatusCodes.Status403Forbidden),
        _ => throw new ArgumentOutOfRangeException(nameof(error), error.Kind, "Unknown kind of error."),
    };

    private static ObjectResult Problem(ControllerBase controller, AppError error, int status) => controller.Problem(
        detail: error.Message, statusCode: status, extensions: new Dictionary<string, object?> { ["code"] = error.Code });

    private static ModelStateDictionary ToModelState(AppError error)
    {
        var state = new ModelStateDictionary();
        foreach (var (field, messages) in error.Fields)
        {
            foreach (var message in messages)
            {
                state.AddModelError(field, message);
            }
        }

        return state;
    }
}
