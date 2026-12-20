using Microsoft.Data.Sqlite;

namespace AviSite.Web.Store;

/// <summary>A project: a named plan that belongs to one team.</summary>
public sealed record ProjectPlan(
    string Id,
    string TeamId,
    string Title,
    string Description,
    bool Archived,
    string Actor,
    string UpdatedUtc);

/// <summary>One piece of work inside a project, with an owner, a status and a start and due date.</summary>
public sealed record ProjectTask(
    string Id,
    string ProjectId,
    string Title,
    string OwnerEmail,
    string Status,
    DateOnly StartDate,
    DateOnly DueDate,
    int Progress,
    string Description);

/// <summary>One line of a project's history: who did what, and when.</summary>
public sealed record ProjectEvent(
    long Id,
    string? TaskId,
    string Action,
    string Actor,
    string AtUtc);

/// <summary>What happened when a task was saved: the saved task's id, or the reason it was refused.</summary>
public sealed record TaskSaveResult(string? TaskId, string? Problem)
{
    public bool Saved => Problem is null;

    public static TaskSaveResult Accepted(string taskId)
    {
        return new TaskSaveResult(taskId, null);
    }

    public static TaskSaveResult Refused(string problem)
    {
        return new TaskSaveResult(null, problem);
    }
}

/// <summary>
/// Project plans in site.db: projects, their tasks, which task depends on which, and a history of changes.
/// The tables are created by a numbered step in <see cref="SiteDb"/>.
/// This class does not check permissions; the endpoints and the page do.
/// </summary>
public sealed class ProjectPlans(SiteDb db)
{
    private const string PlanColumns = "id, team_id, title, description, archived, actor, updated_utc";

    private const string TaskColumns =
        "id, project_id, title, owner_email, status, start_date, due_date, progress, description";

    /// <summary>How many history lines the page shows for one project.</summary>
    private const int HistoryLimit = 100;

    // ---------- Reading ----------

    /// <summary>The projects that belong to any of the given teams, most recently changed first.</summary>
    public IReadOnlyList<ProjectPlan> ListForTeams(IEnumerable<string> teamIds, bool includeArchived = false)
    {
        var ids = teamIds.Distinct().ToArray();
        if (ids.Length == 0)
        {
            return [];
        }

        // SQLite has no list parameter, so each team id gets its own: $team0, $team1, ...
        var parameterNames = ids.Select((_, index) => "$team" + index).ToArray();
        var archivedFilter = includeArchived ? "" : "AND archived = 0";
        var sql = $"""
            SELECT {PlanColumns}
            FROM project_plans
            WHERE team_id IN ({string.Join(", ", parameterNames)}) {archivedFilter}
            ORDER BY updated_utc DESC
            """;

        using var connection = db.Open();
        using var command = SiteDb.Cmd(connection, sql);
        for (var index = 0; index < ids.Length; index++)
        {
            command.Parameters.AddWithValue(parameterNames[index], ids[index]);
        }

        using var reader = command.ExecuteReader();
        var plans = new List<ProjectPlan>();
        while (reader.Read())
        {
            plans.Add(ReadPlan(reader));
        }
        return plans;
    }

    /// <summary>One project by id, or null when there is none.</summary>
    public ProjectPlan? Find(string id)
    {
        var sql = $"SELECT {PlanColumns} FROM project_plans WHERE id = $id";
        using var connection = db.Open();
        using var command = SiteDb.Cmd(connection, sql, null, ("$id", id));
        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadPlan(reader) : null;
    }

    /// <summary>A project's tasks, earliest start first.</summary>
    public IReadOnlyList<ProjectTask> TasksFor(string projectId)
    {
        var sql = $"""
            SELECT {TaskColumns}
            FROM project_tasks
            WHERE project_id = $project
            ORDER BY start_date, due_date
            """;
        using var connection = db.Open();
        using var command = SiteDb.Cmd(connection, sql, null, ("$project", projectId));
        using var reader = command.ExecuteReader();
        var tasks = new List<ProjectTask>();
        while (reader.Read())
        {
            tasks.Add(ReadTask(reader));
        }
        return tasks;
    }

    /// <summary>
    /// Every "depends on" link in a project, read in one query.
    /// The map goes from a task id to the ids of the tasks it depends on; a task with none is absent.
    /// </summary>
    public IReadOnlyDictionary<string, IReadOnlyList<string>> DependenciesFor(string projectId)
    {
        using var connection = db.Open();
        return ReadDependencies(connection, null, projectId);
    }

    /// <summary>A project's most recent history lines, newest first.</summary>
    public IReadOnlyList<ProjectEvent> EventsFor(string projectId)
    {
        const string sql = """
            SELECT id, task_id, action, actor, at_utc
            FROM project_events
            WHERE project_id = $project
            ORDER BY id DESC
            LIMIT $limit
            """;
        using var connection = db.Open();
        using var command = SiteDb.Cmd(connection, sql, null, ("$project", projectId), ("$limit", HistoryLimit));
        using var reader = command.ExecuteReader();
        var events = new List<ProjectEvent>();
        while (reader.Read())
        {
            events.Add(ReadEvent(reader));
        }
        return events;
    }

    // ---------- Writing ----------

    /// <summary>
    /// Creates a project when <paramref name="id"/> is empty, otherwise updates its title and description.
    /// Returns the project's id. A project never moves to another team.
    /// </summary>
    public string SaveProject(string? id, string teamId, string title, string description, string actor)
    {
        var isNew = string.IsNullOrWhiteSpace(id);
        var projectId = isNew ? NewId() : id!;
        var now = UtcNow();
        const string sql = """
            INSERT INTO project_plans (id, team_id, title, description, actor, updated_utc)
            VALUES ($id, $team, $title, $description, $actor, $now)
            ON CONFLICT (id) DO UPDATE SET
                title = excluded.title,
                description = excluded.description,
                actor = excluded.actor,
                updated_utc = excluded.updated_utc
            """;

        using var connection = db.Open();
        using var transaction = connection.BeginTransaction();
        SiteDb.Exec(
            connection,
            sql,
            transaction,
            ("$id", projectId),
            ("$team", teamId),
            ("$title", title),
            ("$description", description),
            ("$actor", actor),
            ("$now", now));
        RecordEvent(connection, transaction, projectId, null, isNew ? "Created" : "Updated", actor, now);
        transaction.Commit();
        return projectId;
    }

    /// <summary>Hides a project from the page. Its tasks and history stay in the database.</summary>
    public void Archive(string projectId, string actor)
    {
        var now = UtcNow();
        const string sql = """
            UPDATE project_plans
            SET archived = 1, actor = $actor, updated_utc = $now
            WHERE id = $id
            """;

        using var connection = db.Open();
        using var transaction = connection.BeginTransaction();
        SiteDb.Exec(connection, sql, transaction, ("$actor", actor), ("$now", now), ("$id", projectId));
        RecordEvent(connection, transaction, projectId, null, "Archived", actor, now);
        transaction.Commit();
    }

    /// <summary>
    /// Creates a task when the draft has no task id, otherwise updates that task, and replaces its
    /// "depends on" links. Refuses a task or dependency from another project, and any link that
    /// would make tasks depend on each other in a loop. Nothing is stored when the save is refused.
    /// </summary>
    public TaskSaveResult SaveTask(ProjectTaskDraft draft, string actor)
    {
        using var connection = db.Open();
        // Leaving this method without Commit rolls everything back when the transaction is disposed.
        using var transaction = connection.BeginTransaction();

        var isNew = string.IsNullOrWhiteSpace(draft.TaskId);
        if (!isNew && !TaskIsInProject(connection, transaction, draft.ProjectId, draft.TaskId!))
        {
            return TaskSaveResult.Refused(ProjectProblem.TaskNotInProject);
        }
        var taskId = isNew ? NewId() : draft.TaskId!;

        var dependencyIds = draft.DependencyIds
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct()
            .ToArray();
        if (dependencyIds.Contains(taskId))
        {
            return TaskSaveResult.Refused(ProjectProblem.DependencyLoop);
        }
        if (dependencyIds.Any(id => !TaskIsInProject(connection, transaction, draft.ProjectId, id)))
        {
            return TaskSaveResult.Refused(ProjectProblem.DependencyNotInProject);
        }

        var now = UtcNow();
        UpsertTask(connection, transaction, draft, taskId, actor, now);
        ReplaceDependencies(connection, transaction, taskId, dependencyIds);

        var allDependencies = ReadDependencies(connection, transaction, draft.ProjectId);
        if (ProjectPlanRules.HasLoop(allDependencies))
        {
            return TaskSaveResult.Refused(ProjectProblem.DependencyLoop);
        }

        RecordEvent(connection, transaction, draft.ProjectId, taskId, "TaskSaved", actor, now);
        transaction.Commit();
        return TaskSaveResult.Accepted(taskId);
    }

    // ---------- Helpers ----------

    private static void UpsertTask(
        SqliteConnection connection,
        SqliteTransaction transaction,
        ProjectTaskDraft draft,
        string taskId,
        string actor,
        string now)
    {
        const string sql = """
            INSERT INTO project_tasks
                (id, project_id, title, owner_email, status, start_date, due_date, progress, description,
                 actor, updated_utc)
            VALUES
                ($id, $project, $title, $owner, $status, $start, $due, $progress, $description,
                 $actor, $now)
            ON CONFLICT (id) DO UPDATE SET
                title = excluded.title,
                owner_email = excluded.owner_email,
                status = excluded.status,
                start_date = excluded.start_date,
                due_date = excluded.due_date,
                progress = excluded.progress,
                description = excluded.description,
                actor = excluded.actor,
                updated_utc = excluded.updated_utc
            """;
        SiteDb.Exec(
            connection,
            sql,
            transaction,
            ("$id", taskId),
            ("$project", draft.ProjectId),
            ("$title", draft.Title),
            ("$owner", draft.OwnerEmail),
            ("$status", draft.Status),
            ("$start", draft.StartDate.ToString(ProjectPlanRules.DateFormat)),
            ("$due", draft.DueDate.ToString(ProjectPlanRules.DateFormat)),
            ("$progress", draft.Progress),
            ("$description", draft.Description),
            ("$actor", actor),
            ("$now", now));
    }

    private static void ReplaceDependencies(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string taskId,
        IReadOnlyList<string> dependencyIds)
    {
        SiteDb.Exec(
            connection,
            "DELETE FROM project_dependencies WHERE task_id = $task",
            transaction,
            ("$task", taskId));

        foreach (var dependencyId in dependencyIds)
        {
            SiteDb.Exec(
                connection,
                "INSERT INTO project_dependencies (task_id, depends_on) VALUES ($task, $dependsOn)",
                transaction,
                ("$task", taskId),
                ("$dependsOn", dependencyId));
        }
    }

    private static IReadOnlyDictionary<string, IReadOnlyList<string>> ReadDependencies(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        string projectId)
    {
        const string sql = """
            SELECT link.task_id, link.depends_on
            FROM project_dependencies AS link
            JOIN project_tasks AS task ON task.id = link.task_id
            WHERE task.project_id = $project
            ORDER BY link.task_id, link.depends_on
            """;
        using var command = SiteDb.Cmd(connection, sql, transaction, ("$project", projectId));
        using var reader = command.ExecuteReader();

        var dependsOn = new Dictionary<string, List<string>>();
        while (reader.Read())
        {
            var taskId = reader.GetString(0);
            if (!dependsOn.TryGetValue(taskId, out var dependencies))
            {
                dependencies = [];
                dependsOn[taskId] = dependencies;
            }
            dependencies.Add(reader.GetString(1));
        }
        return dependsOn.ToDictionary(pair => pair.Key, pair => (IReadOnlyList<string>)pair.Value);
    }

    private static bool TaskIsInProject(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string projectId,
        string taskId)
    {
        const string sql = "SELECT 1 FROM project_tasks WHERE id = $task AND project_id = $project";
        using var command = SiteDb.Cmd(connection, sql, transaction, ("$task", taskId), ("$project", projectId));
        return command.ExecuteScalar() is not null;
    }

    private static void RecordEvent(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string projectId,
        string? taskId,
        string action,
        string actor,
        string now)
    {
        const string sql = """
            INSERT INTO project_events (project_id, task_id, action, actor, at_utc)
            VALUES ($project, $task, $action, $actor, $now)
            """;
        SiteDb.Exec(
            connection,
            sql,
            transaction,
            ("$project", projectId),
            ("$task", taskId),
            ("$action", action),
            ("$actor", actor),
            ("$now", now));
    }

    private static ProjectPlan ReadPlan(SqliteDataReader reader)
    {
        return new ProjectPlan(
            Id: reader.GetString(0),
            TeamId: reader.GetString(1),
            Title: reader.GetString(2),
            Description: reader.GetString(3),
            Archived: reader.GetInt32(4) != 0,
            Actor: reader.GetString(5),
            UpdatedUtc: reader.GetString(6));
    }

    private static ProjectTask ReadTask(SqliteDataReader reader)
    {
        return new ProjectTask(
            Id: reader.GetString(0),
            ProjectId: reader.GetString(1),
            Title: reader.GetString(2),
            OwnerEmail: reader.GetString(3),
            Status: reader.GetString(4),
            StartDate: DateOnly.ParseExact(reader.GetString(5), ProjectPlanRules.DateFormat),
            DueDate: DateOnly.ParseExact(reader.GetString(6), ProjectPlanRules.DateFormat),
            Progress: reader.GetInt32(7),
            Description: reader.GetString(8));
    }

    private static ProjectEvent ReadEvent(SqliteDataReader reader)
    {
        return new ProjectEvent(
            Id: reader.GetInt64(0),
            TaskId: reader.IsDBNull(1) ? null : reader.GetString(1),
            Action: reader.GetString(2),
            Actor: reader.GetString(3),
            AtUtc: reader.GetString(4));
    }

    private static string NewId()
    {
        return Guid.NewGuid().ToString("N");
    }

    /// <summary>The current time as round-trip UTC text, the form every timestamp in these tables uses.</summary>
    private static string UtcNow()
    {
        return DateTimeOffset.UtcNow.ToString("O");
    }
}
