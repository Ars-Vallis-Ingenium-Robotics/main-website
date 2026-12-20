using System.Globalization;
using AviSite.Web.Store;

namespace AviSite.Web.Components.Projects;

/// <summary>The "Show tasks" choices on the projects page and what each one shows.</summary>
public static class ProjectFilter
{
    public const string All = "all";
    public const string Overdue = "overdue";
    public const string DueSoon = "next";

    /// <summary>How many days ahead "Due in 7 days" looks.</summary>
    private const int DueSoonDays = 7;

    private const string DoneStatus = "Done";

    public static readonly IReadOnlyList<(string Value, string Label)> Choices =
    [
        (All, "All tasks"),
        (Overdue, "Overdue tasks"),
        (DueSoon, "Due in 7 days"),
    ];

    /// <summary>True when the task belongs in the list for the chosen filter.</summary>
    public static bool Shows(string? filter, ProjectTask task, DateOnly today)
    {
        return filter switch
        {
            Overdue => IsOverdue(task, today),
            DueSoon => task.DueDate >= today && task.DueDate <= today.AddDays(DueSoonDays),
            _ => true,
        };
    }

    /// <summary>A task is overdue once its due date has passed, unless it is already done.</summary>
    public static bool IsOverdue(ProjectTask task, DateOnly today)
    {
        return task.DueDate < today && task.Status != DoneStatus;
    }
}

/// <summary>
/// The span of dates a project's timeline covers, and where each task's bar sits on it.
/// Positions are whole percentages of the timeline's width.
/// </summary>
public sealed record ProjectTimelineScale(DateOnly First, DateOnly Last)
{
    public int SpanDays => Math.Max(1, Last.DayNumber - First.DayNumber + 1);

    public DateOnly Middle => First.AddDays(SpanDays / 2);

    /// <summary>The timeline runs from the earliest start to the latest due date of all the tasks.</summary>
    public static ProjectTimelineScale For(IReadOnlyList<ProjectTask> tasks, DateOnly today)
    {
        if (tasks.Count == 0)
        {
            return new ProjectTimelineScale(today, today.AddDays(1));
        }
        var first = tasks.Min(task => task.StartDate);
        var last = tasks.Max(task => task.DueDate);
        return new ProjectTimelineScale(first, last);
    }

    /// <summary>How far from the left edge the task's bar starts.</summary>
    public int StartPercent(ProjectTask task)
    {
        var daysFromStart = task.StartDate.DayNumber - First.DayNumber;
        return Math.Clamp(daysFromStart * 100 / SpanDays, 0, 99);
    }

    /// <summary>How wide the task's bar is. A bar is never narrower than 1% and never runs past the edge.</summary>
    public int LengthPercent(ProjectTask task)
    {
        var days = task.DueDate.DayNumber - task.StartDate.DayNumber + 1;
        var roomLeft = 100 - StartPercent(task);
        return Math.Clamp(days * 100 / SpanDays, 1, roomLeft);
    }
}

/// <summary>Everything the page needs to draw one project, read from the database once.</summary>
public sealed class ProjectView
{
    public required ProjectPlan Plan { get; init; }

    /// <summary>Every task in the project, earliest start first.</summary>
    public required IReadOnlyList<ProjectTask> Tasks { get; init; }

    /// <summary>The tasks left after the "Show tasks" filter.</summary>
    public required IReadOnlyList<ProjectTask> VisibleTasks { get; init; }

    /// <summary>From a task id to the ids of the tasks it depends on.</summary>
    public required IReadOnlyDictionary<string, IReadOnlyList<string>> DependsOn { get; init; }

    public required IReadOnlyList<ProjectEvent> Events { get; init; }

    /// <summary>True when the signed-in person may edit this project and its tasks.</summary>
    public required bool CanManage { get; init; }

    public required DateOnly Today { get; init; }

    public required ProjectTimelineScale Scale { get; init; }

    public static ProjectView Load(
        ProjectPlans store,
        ProjectPlan plan,
        bool canManage,
        string? filter,
        DateOnly today)
    {
        var tasks = store.TasksFor(plan.Id);
        return new ProjectView
        {
            Plan = plan,
            Tasks = tasks,
            VisibleTasks = tasks.Where(task => ProjectFilter.Shows(filter, task, today)).ToArray(),
            DependsOn = store.DependenciesFor(plan.Id),
            Events = store.EventsFor(plan.Id),
            CanManage = canManage,
            Today = today,
            Scale = ProjectTimelineScale.For(tasks, today),
        };
    }

    public bool IsOverdue(ProjectTask task)
    {
        return ProjectFilter.IsOverdue(task, Today);
    }

    public bool DependsOnTask(ProjectTask task, ProjectTask other)
    {
        return DependencyIds(task).Contains(other.Id);
    }

    /// <summary>The titles of the tasks this one depends on, as "Design, Build". Empty when it has none.</summary>
    public string DependencyTitles(ProjectTask task)
    {
        var titles = DependencyIds(task).Select(TitleOf);
        return string.Join(", ", titles);
    }

    private IReadOnlyList<string> DependencyIds(ProjectTask task)
    {
        return DependsOn.TryGetValue(task.Id, out var ids) ? ids : [];
    }

    private string TitleOf(string taskId)
    {
        return Tasks.FirstOrDefault(task => task.Id == taskId)?.Title ?? "unknown";
    }
}

/// <summary>The words and date formats the projects page shows.</summary>
public static class ProjectText
{
    private const string GenericProblem = "Not saved. Check the form and try again.";

    private static readonly IReadOnlyDictionary<string, string> ResultMessages = new Dictionary<string, string>
    {
        ["saved"] = "Project saved.",
        ["archived"] = "Project archived.",
        ["task-saved"] = "Milestone saved.",
    };

    private static readonly IReadOnlyDictionary<string, string> ProblemMessages = new Dictionary<string, string>
    {
        [ProjectProblem.TitleMissing] = "Not saved: a title is required.",
        [ProjectProblem.TitleTooLong] = "Not saved: the title is longer than 120 characters.",
        [ProjectProblem.DescriptionTooLong] = "Not saved: the description is longer than 2,000 characters.",
        [ProjectProblem.OwnerInvalid] = "Not saved: the owner needs a valid email address.",
        [ProjectProblem.DatesInvalid] = "Not saved: enter a start date and a due date.",
        [ProjectProblem.DueBeforeStart] = "Not saved: the due date is before the start date.",
        [ProjectProblem.ProgressInvalid] = "Not saved: progress must be a whole number from 0 to 100.",
        [ProjectProblem.StatusUnknown] = "Not saved: that status is not one of the choices.",
        [ProjectProblem.TaskNotInProject] = "Not saved: that milestone is not part of this project.",
        [ProjectProblem.DependencyNotInProject] =
            "Not saved: a milestone can only depend on milestones in the same project.",
        [ProjectProblem.DependencyLoop] =
            "Not saved: that would make milestones depend on each other in a loop.",
    };

    /// <summary>
    /// The sentence for a "result" code from the address bar, or null when there is nothing to say.
    /// Only fixed sentences are returned, so text typed into the address is never shown on the page.
    /// </summary>
    public static string? ResultMessage(string? result)
    {
        return result is not null && ResultMessages.TryGetValue(result, out var message) ? message : null;
    }

    /// <summary>The sentence for a "problem" code from the address bar, or null when there is none.</summary>
    public static string? ProblemMessage(string? problem)
    {
        if (string.IsNullOrEmpty(problem))
        {
            return null;
        }
        return ProblemMessages.TryGetValue(problem, out var message) ? message : GenericProblem;
    }

    /// <summary>A date as "Dec 7, 2026".</summary>
    public static string Date(DateOnly date)
    {
        return date.ToString("MMM d, yyyy", CultureInfo.InvariantCulture);
    }

    /// <summary>A date without its year, as "Dec 7".</summary>
    public static string ShortDate(DateOnly date)
    {
        return date.ToString("MMM d", CultureInfo.InvariantCulture);
    }

    /// <summary>A task's start and due date as "Dec 7, 2026 to Dec 14, 2026".</summary>
    public static string DateRange(ProjectTask task)
    {
        return $"{Date(task.StartDate)} to {Date(task.DueDate)}";
    }

    /// <summary>
    /// A stored UTC timestamp as Pacific time, "Dec 19, 2026, 10:28 PM".
    /// Text that is not a timestamp is returned unchanged.
    /// </summary>
    public static string Moment(string utcText)
    {
        var parsed = DateTimeOffset.TryParse(
            utcText,
            CultureInfo.InvariantCulture,
            DateTimeStyles.RoundtripKind,
            out var moment);
        if (!parsed)
        {
            return utcText;
        }
        return moment.ToPacific().ToString("MMM d, yyyy, h:mm tt", CultureInfo.InvariantCulture);
    }

    /// <summary>Today's date where the club is, so "overdue" changes at Pacific midnight.</summary>
    public static DateOnly TodayInPacific()
    {
        return DateOnly.FromDateTime(DateTimeOffset.UtcNow.ToPacific().DateTime);
    }

    /// <summary>The CSS class that colours a timeline bar by status, such as "gantt-bar--in-progress".</summary>
    public static string StatusClass(string status)
    {
        return "gantt-bar--" + status.ToLowerInvariant().Replace(' ', '-');
    }
}
