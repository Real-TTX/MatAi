using MatAi.Core.Entities;

namespace MatAi.Web.Support;

/// <summary>The colour of the state of an automation's run (the words say it too, COLOR-04).</summary>
public static class RunTone
{
    public static string Of(AutomationRunStatus status) => status switch
    {
        AutomationRunStatus.Done => "mat-pill--ok",
        AutomationRunStatus.Waiting => "mat-pill--info",
        AutomationRunStatus.Queued or AutomationRunStatus.Running => "mat-pill--busy",
        AutomationRunStatus.Failed => "mat-pill--error",
        AutomationRunStatus.OverBudget or AutomationRunStatus.OutOfSteps => "mat-pill--warn",
        _ => "mat-pill--plain",
    };
}
