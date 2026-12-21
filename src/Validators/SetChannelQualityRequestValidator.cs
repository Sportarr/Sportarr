using FluentValidation;
using Sportarr.Api.Models;

namespace Sportarr.Api.Validators;

public class SetChannelQualityRequestValidator : AbstractValidator<SetChannelQualityRequest>
{
    public SetChannelQualityRequestValidator()
    {
        RuleFor(x => x.Score)
            .InclusiveBetween(0, 1000)
            .When(x => x.Score.HasValue);

        RuleFor(x => x.Label)
            .MaximumLength(16)
            .When(x => x.Label is not null);

        // A label on its own carries no ranking. The score decides.
        RuleFor(x => x.Score)
            .NotNull()
            .When(x => !string.IsNullOrEmpty(x.Label))
            .WithMessage("A quality label needs a score.");
    }
}
