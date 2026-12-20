using AviSite.Web.Store;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Mvc;

namespace AviSite.Web.Endpoints;

/// <summary>
/// The form posts behind the project planning page (/admin/projects).
/// Every write needs someone who can manage the project's team. Each handler answers with a redirect
/// back to the page, carrying either what was done or a code for why it was refused.
/// </summary>
public static class ProjectPlanEndpoints
{
    private const string PagePath = "/admin/projects";

    /// <summary>Call beside the other module registrations in Program.cs.</summary>
    public static void AddProjectPlanModule(this IServiceCollection services)
    {
        services.AddSingleton<ProjectPlans>();
    }

    /// <summary>Call beside the other endpoint mappings in Program.cs.</summary>
    public static void MapProjectPlanEndpoints(this WebApplication app)
    {
        var group = app.MapGroup(PagePath).RequireAuthorization(AdminEndpoints.QrPolicy);
        group.MapPost("/save", SaveProject);
        group.MapPost("/{id}/archive", ArchiveProject);
        group.MapPost("/{id}/task", SaveTask);
    }

    /// <summary>Creates a project in a team, or renames an existing one.</summary>
    private static async Task<IResult> SaveProject(
        [FromForm] string? id,
        [FromForm] string? teamId,
        [FromForm] string? title,
        [FromForm] string? description,
        HttpContext http,
        IAccountStore accounts,
        ProjectPlans store)
    {
        var access = await http.AccessAsync(accounts);
        var actor = access.Account?.Email;
        var team = access.Tree.Find(teamId);
        if (actor is null || team is null || !access.CanSee(team.Id) || !access.CanManageGroup(team.Id))
        {
            return Results.NotFound();
        }

        var existing = string.IsNullOrWhiteSpace(id) ? null : store.Find(id);
        if (existing is not null && (existing.TeamId != team.Id || existing.Archived))
        {
            // The form named a project that belongs to a different team, or one that has been archived.
            return Results.NotFound();
        }

        var cleanTitle = ProjectPlanRules.Trimmed(title);
        var cleanDescription = ProjectPlanRules.Trimmed(description);
        var problem = ProjectPlanRules.CheckProjectText(cleanTitle, cleanDescription);
        if (problem is not null)
        {
            return BackWithProblem(problem, existing?.Id);
        }

        var projectId = store.SaveProject(existing?.Id, team.Id, cleanTitle, cleanDescription, actor);
        return BackWithResult("saved", projectId);
    }

    /// <summary>Hides a project from the page.</summary>
    private static async Task<IResult> ArchiveProject(
        [FromRoute] string id,
        HttpContext http,
        IAccountStore accounts,
        ProjectPlans store,
        IAntiforgery antiforgery)
    {
        // This handler binds no form field, so the framework does not check the anti-forgery token
        // for it. Check it here, or another site could submit this form for a signed-in lead.
        if (!await antiforgery.IsRequestValidAsync(http))
        {
            return Results.BadRequest();
        }

        var access = await http.AccessAsync(accounts);
        var actor = access.Account?.Email;
        var project = store.Find(id);
        if (actor is null || project is null || !CanManageProject(access, project))
        {
            return Results.NotFound();
        }

        store.Archive(project.Id, actor);
        return BackWithResult("archived", project.Id);
    }

    /// <summary>Adds a task to a project, or updates one of its tasks.</summary>
    private static async Task<IResult> SaveTask(
        [FromRoute] string id,
        [FromForm] string? taskId,
        [FromForm] string? title,
        [FromForm] string? ownerEmail,
        [FromForm] string? status,
        [FromForm] string? startDate,
        [FromForm] string? dueDate,
        [FromForm] string? progress,
        [FromForm] string? description,
        HttpContext http,
        IAccountStore accounts,
        ProjectPlans store)
    {
        var access = await http.AccessAsync(accounts);
        var actor = access.Account?.Email;
        var project = store.Find(id);
        if (actor is null || project is null || !CanManageProject(access, project))
        {
            return Results.NotFound();
        }

        var taskForm = new ProjectTaskForm(title, ownerEmail, status, startDate, dueDate, progress, description);
        var dependencyIds = await ReadDependencyIds(http);
        var problem = ProjectPlanRules.ReadTask(taskForm, project.Id, taskId, dependencyIds, out var draft);
        if (problem is not null)
        {
            return BackWithProblem(problem, project.Id);
        }

        var result = store.SaveTask(draft!, actor);
        return result.Saved
            ? BackWithResult("task-saved", project.Id)
            : BackWithProblem(result.Problem!, project.Id);
    }

    /// <summary>
    /// The ticked "depends on" boxes. They all share one field name, so they are read from the form
    /// as a list instead of being bound to a single parameter.
    /// </summary>
    private static async Task<IReadOnlyList<string>> ReadDependencyIds(HttpContext http)
    {
        var form = await http.Request.ReadFormAsync(http.RequestAborted);
        return form["dependency"]
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value!)
            .ToArray();
    }

    /// <summary>
    /// True when the person leads the project's team and the project is still active.
    /// An archived project is hidden from the page, so it cannot be changed either.
    /// </summary>
    private static bool CanManageProject(Access access, ProjectPlan project)
    {
        var teamStillExists = access.Tree.Find(project.TeamId) is not null;
        return teamStillExists && !project.Archived && access.CanManageGroup(project.TeamId);
    }

    private static IResult BackWithResult(string result, string? projectId)
    {
        return BackToPage("result", result, projectId);
    }

    private static IResult BackWithProblem(string problem, string? projectId)
    {
        return BackToPage("problem", problem, projectId);
    }

    private static IResult BackToPage(string name, string value, string? projectId)
    {
        var url = $"{PagePath}?{name}={Uri.EscapeDataString(value)}";
        if (projectId is not null)
        {
            url += "&id=" + Uri.EscapeDataString(projectId);
        }
        return Results.LocalRedirect(url);
    }
}
