using MatAi.Core.Gateway;

namespace MatAi.Web.Support;

/// <summary>
/// The options of a select of virtual models (<c>_ModelOptions</c>): every choice with what it lacks in its label ("default (no route yet)"), and the value that
/// is stored although no model of that name exists any more, so a page never quietly shows another one.
/// </summary>
public sealed record ModelOptions(IReadOnlyList<ModelChoice> Choices, string? Selected)
{
    /// <summary>The stored name when no choice has it (a model deleted or renamed outside MatAi).</summary>
    public string? Missing => string.IsNullOrEmpty(Selected) || Choices.Any(c => string.Equals(c.Name, Selected, StringComparison.OrdinalIgnoreCase)) ? null : Selected;

    public bool IsSelected(ModelChoice choice) => string.Equals(choice.Name, Selected, StringComparison.OrdinalIgnoreCase);
}
