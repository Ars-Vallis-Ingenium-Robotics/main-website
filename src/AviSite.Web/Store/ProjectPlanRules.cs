using System.Globalization;
using System.Text.RegularExpressions;

namespace AviSite.Web.Store;

/// <summary>
/// Short codes for why a project or task could not be saved.
/// They travel in the redirect back to the page, which turns each into a sentence.
/// </summary>
public static class ProjectProblem
{
    public const string TitleMissing = "title-missing";
    public const string TitleTooLong = "title-long";
    public const string DescriptionTooLong = "description-long";
    public const string OwnerInvalid = "owner";
    public const string DatesInvalid = "dates";
    public const string DueBeforeStart = "due-before-start";
    public const string ProgressInvalid = "progress";
    public const string StatusUnknown = "status";
    public const string TaskNotInProject = "task";
    public const string DependencyNotInProject = "dependency";
    public const string DependencyLoop = "loop";
}

/// <summary>A task exactly as the form sent it: every value is still unchecked text.</summary>
public sealed record ProjectTaskForm(
    string? Title,
    string? OwnerEmail,
    string? Status,
    string? StartDate,
    string? DueDate,
    string? Progress,
    string? Description);

/// <summary>A task whose own values have passed <see cref="ProjectPlanRules"/> and are ready to store.</summary>
public sealed record ProjectTaskDraft(
    string ProjectId,
    string? TaskId,
    string Title,
    string OwnerEmail,
    string Status,
    DateOnly StartDate,
    DateOnly DueDate,
    int Progress,
    string Description,
    IReadOnlyList<string> DependencyIds);

/// <summary>The rules a project or task must meet before it is saved. Nothing here touches the database.</summary>
public static partial class ProjectPlanRules
{
    public const int TitleMaxLength = 120;
    public const int DescriptionMaxLength = 2000;
    public const int OwnerEmailMaxLength = 254;

    /// <summary>The date format HTML date inputs send, and the format dates are stored in.</summary>
    public const string DateFormat = "yyyy-MM-dd";

    public const string DefaultStatus = "Planned";

    public static readonly IReadOnlyList<string> Statuses =
    [
        DefaultStatus,
        "In progress",
        "Blocked",
        "Done",
    ];

    /// <summary>Form text with the surrounding spaces removed; a missing value becomes empty text.</summary>
    public static string Trimmed(string? text)
    {
        return (text ?? "").Trim();
    }

    /// <summary>Checks a project's title and description. Returns a problem code, or null when both are fine.</summary>
    public static string? CheckProjectText(string title, string description)
    {
        return CheckTitle(title) ?? CheckDescription(description);
    }

    /// <summary>
    /// Checks every value of a task that can be judged without the database.
    /// Returns a problem code and no draft, or null and the draft to store.
    /// </summary>
    public static string? ReadTask(
        ProjectTaskForm form,
        string projectId,
        string? taskId,
        IReadOnlyList<string> dependencyIds,
        out ProjectTaskDraft? draft)
    {
        draft = null;
        var title = Trimmed(form.Title);
        var ownerEmail = Trimmed(form.OwnerEmail);
        var description = Trimmed(form.Description);
        var status = string.IsNullOrWhiteSpace(form.Status) ? DefaultStatus : form.Status;

        var textProblem = CheckTitle(title) ?? CheckOwnerEmail(ownerEmail) ?? CheckDescription(description);
        if (textProblem is not null)
        {
            return textProblem;
        }

        var scheduleProblem = CheckSchedule(form.StartDate, form.DueDate, out var startDate, out var dueDate);
        if (scheduleProblem is not null)
        {
            return scheduleProblem;
        }

        var progressProblem = CheckProgress(form.Progress, out var progress);
        if (progressProblem is not null)
        {
            return progressProblem;
        }

        if (!Statuses.Contains(status))
        {
            return ProjectProblem.StatusUnknown;
        }

        draft = new ProjectTaskDraft(
            projectId,
            taskId,
            title,
            ownerEmail,
            status,
            startDate,
            dueDate,
            progress,
            description,
            dependencyIds);
        return null;
    }

    /// <summary>
    /// True when following "depends on" links from some task leads back to that same task.
    /// The map goes from a task id to the ids of the tasks it depends on.
    /// </summary>
    public static bool HasLoop(IReadOnlyDictionary<string, IReadOnlyList<string>> dependsOn)
    {
        // Tasks whose links have all been followed to the end without finding a loop.
        var finished = new HashSet<string>();

        foreach (var start in dependsOn.Keys)
        {
            if (!finished.Contains(start) && PathLoopsBack(start, dependsOn, finished))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Walks every chain of links that begins at <paramref name="start"/>.
    /// True when a chain reaches a task that is already on it.
    /// </summary>
    private static bool PathLoopsBack(
        string start,
        IReadOnlyDictionary<string, IReadOnlyList<string>> dependsOn,
        HashSet<string> finished)
    {
        // The chain being walked is kept in a list here, not as one method call inside another.
        // A project with a very long chain of tasks would otherwise run the program out of call stack.
        var path = new Stack<(string TaskId, int NextLink)>();
        var onPath = new HashSet<string> { start };
        path.Push((start, 0));

        while (path.Count > 0)
        {
            var (taskId, nextLink) = path.Pop();
            var links = LinksFrom(taskId, dependsOn);
            if (nextLink == links.Count)
            {
                // Every link from this task has been followed. Step back to the task before it.
                onPath.Remove(taskId);
                finished.Add(taskId);
                continue;
            }

            // Remember to come back for this task's next link, then follow the current one.
            path.Push((taskId, nextLink + 1));
            var next = links[nextLink];
            if (onPath.Contains(next))
            {
                return true;
            }
            if (finished.Contains(next))
            {
                continue;
            }
            onPath.Add(next);
            path.Push((next, 0));
        }
        return false;
    }

    private static IReadOnlyList<string> LinksFrom(
        string taskId,
        IReadOnlyDictionary<string, IReadOnlyList<string>> dependsOn)
    {
        return dependsOn.TryGetValue(taskId, out var links) ? links : [];
    }

    private static string? CheckTitle(string title)
    {
        if (title.Length == 0)
        {
            return ProjectProblem.TitleMissing;
        }
        return title.Length > TitleMaxLength ? ProjectProblem.TitleTooLong : null;
    }

    private static string? CheckDescription(string description)
    {
        // A description is optional, so empty text is fine.
        return description.Length > DescriptionMaxLength ? ProjectProblem.DescriptionTooLong : null;
    }

    private static string? CheckOwnerEmail(string ownerEmail)
    {
        var looksLikeEmail = ownerEmail.Length <= OwnerEmailMaxLength && EmailShape().IsMatch(ownerEmail);
        return looksLikeEmail ? null : ProjectProblem.OwnerInvalid;
    }

    private static string? CheckSchedule(
        string? startText,
        string? dueText,
        out DateOnly startDate,
        out DateOnly dueDate)
    {
        dueDate = default;
        if (!TryReadDate(startText, out startDate) || !TryReadDate(dueText, out dueDate))
        {
            return ProjectProblem.DatesInvalid;
        }
        return dueDate < startDate ? ProjectProblem.DueBeforeStart : null;
    }

    private static bool TryReadDate(string? text, out DateOnly date)
    {
        return DateOnly.TryParseExact(text, DateFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out date);
    }

    private static string? CheckProgress(string? text, out int progress)
    {
        var isWholeNumber = int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out progress);
        return isWholeNumber && progress is >= 0 and <= 100 ? null : ProjectProblem.ProgressInvalid;
    }

    // Something, an @, something, a dot, something: enough to catch typos without rejecting real addresses.
    [GeneratedRegex(@"^[^@\s]+@[^@\s]+\.[^@\s]+$")]
    private static partial Regex EmailShape();
}
