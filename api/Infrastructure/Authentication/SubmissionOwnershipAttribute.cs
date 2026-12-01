using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.EntityFrameworkCore;
using Probate.Api.Services;
using Probate.Db.Models;

namespace Probate.Api.Infrastructure.Authentication;

[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
public sealed class SubmissionOwnershipAttribute : TypeFilterAttribute
{
    public SubmissionOwnershipAttribute(string idParameter = "")
        : base(typeof(SubmissionOwnershipFilter))
    {
        Arguments = new object[] { idParameter };
        // Identity/resource checks must precede ApiController's automatic model validation.
        Order = -4000;
    }
}

public sealed class SubmissionOwnershipFilter : IAsyncActionFilter
{
    private readonly ProbateDbContext _db;
    private readonly string _idParameter;

    public SubmissionOwnershipFilter(ProbateDbContext db, string idParameter)
    {
        _db = db;
        _idParameter = idParameter;
    }

    /// <summary>
    /// Requires a user ID on every submission/step endpoint. A route submission ID must
    /// be owned by that user ID.
    /// </summary>
    public async Task OnActionExecutionAsync(
        ActionExecutingContext context,
        ActionExecutionDelegate next
    )
    {
        var owner = SubmissionOwner.FromPrincipal(context.HttpContext.User);
        if (owner == null)
        {
            context.Result = new UnauthorizedObjectResult(
                new { message = "Unable to identify current user." }
            );
            return;
        }

        if (_idParameter.Length == 0)
        {
            await next();
            return;
        }

        var cancellationToken = context.HttpContext.RequestAborted;
        // Use the same response for missing and foreign submissions to avoid disclosing existence.
        if (
            !context.ActionArguments.TryGetValue(_idParameter, out var value)
            || value is not Guid publicId
            || !await _db
                .Submissions.OwnedBy(owner)
                .AnyAsync(s => s.PublicId == publicId, cancellationToken)
        )
        {
            context.Result = new NotFoundObjectResult(new { message = "Submission not found." });
            return;
        }

        await next();
    }
}
