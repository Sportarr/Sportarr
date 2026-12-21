using FluentValidation;
using Sportarr.Api.Models.Requests;

namespace Sportarr.Api.Validators;

public sealed class UpdateTeamPriorityRequestValidator : AbstractValidator<UpdateTeamPriorityRequest>
{
    public UpdateTeamPriorityRequestValidator()
    {
        RuleFor(x => x.Priority).InclusiveBetween(0, 100);
    }
}
