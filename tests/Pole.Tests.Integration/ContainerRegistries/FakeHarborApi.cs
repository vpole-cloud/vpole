// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Web;
using Xunit.Sdk;

namespace Pole.Tests.Integration.ContainerRegistries;

/// <summary>
///     Applies the rules of Harbor 2.15 for finding projects and robots: robots are searched in one
///     level and project, <c>=</c> matches a stored name exactly and <c>=~</c> matches a part of it.
///     <c>HarborContractTests</c> checks the same behavior against a real Harbor.
/// </summary>
internal sealed class FakeHarborApi : HttpMessageHandler
{
    private const int MaxPageSize = 100;
    private readonly Dictionary<long, string> _projects = [];
    private readonly Dictionary<long, (long ProjectId, string StoredName)> _robots = [];

    public List<string> Calls { get; } = [];
    public IReadOnlyCollection<long> RobotIds => _robots.Keys;
    public HttpStatusCode? ProjectListFailure { get; set; }

    /// <summary>The page of a robot search that Harbor answers with an error.</summary>
    public int? FailingRobotPage { get; set; }

    /// <summary>Runs before Harbor handles a robot deletion, to simulate a concurrent change.</summary>
    public Action<long>? BeforeRobotDeletion { get; set; }

    public void AddProject(long id, string name) => _projects.Add(id, name);

    public void AddProjectRobot(
        long id,
        long projectId,
        string name) => _robots.Add(id, (projectId, $"{_projects[projectId]}+{name}"));

    public void AddSystemRobot(long id, string name) => _robots.Add(id, (0, name));

    public void RemoveRobot(long id) => _robots.Remove(id);

    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        var uri = request.RequestUri!;
        Calls.Add($"{request.Method} {uri.PathAndQuery}");
        var parameters = HttpUtility.ParseQueryString(uri.Query);
        const string robotPath = "/api/v2.0/robots/";
        if (request.Method == HttpMethod.Get && uri.AbsolutePath == "/api/v2.0/projects")
            return Task.FromResult(ListProjects(parameters["name"]!, parameters["page"]!, parameters["page_size"]!));
        if (request.Method == HttpMethod.Get && uri.AbsolutePath == "/api/v2.0/robots")
            return Task.FromResult(ListRobots(parameters["q"]!, parameters["page"]!, parameters["page_size"]!));
        if (request.Method == HttpMethod.Delete && uri.AbsolutePath.StartsWith(robotPath, StringComparison.Ordinal))
            return Task.FromResult(DeleteRobot(ParseNumber(uri.AbsolutePath[robotPath.Length..])));

        throw new XunitException($"Unexpected Harbor request: {request.Method} {uri.PathAndQuery}");
    }

    private HttpResponseMessage ListProjects(
        string name,
        string page,
        string pageSize) => ProjectListFailure is { } failure
        ? new HttpResponseMessage(failure)
        : Page(
            _projects.Where(project => project.Value.Contains(name, StringComparison.OrdinalIgnoreCase))
                .OrderBy(project => project.Value, StringComparer.Ordinal)
                .Select(project => new { project_id = project.Key, name = project.Value }),
            page,
            pageSize);

    private HttpResponseMessage ListRobots(
        string query,
        string page,
        string pageSize)
    {
        if (ParseNumber(page) == FailingRobotPage)
            return new HttpResponseMessage(HttpStatusCode.InternalServerError);

        var keywords = new Dictionary<string, string>(StringComparer.Ordinal);
        // Harbor decodes the value of q once more before it splits it.
        foreach (var condition in HttpUtility.UrlDecode(query).Split(','))
        {
            var parts = condition.Split('=', 2);
            if (parts.Length != 2 || parts[0].Length == 0 || parts[1].Length == 0)
                return new HttpResponseMessage(HttpStatusCode.BadRequest);
            keywords[parts[0]] = parts[1];
        }

        // Without a level, Harbor searches only the system robots.
        var projectId = 0L;
        if (keywords.GetValueOrDefault("Level", "system") == "project" &&
            (!keywords.TryGetValue("ProjectID", out var requestedProject) || !long.TryParse(
                requestedProject,
                CultureInfo.InvariantCulture,
                out projectId) || projectId <= 0))
            return new HttpResponseMessage(HttpStatusCode.BadRequest);

        return Page(
            _robots.Where(robot => robot.Value.ProjectId == projectId && (!keywords.TryGetValue("name", out var name) ||
                    NameMatches(robot.Value.StoredName, name)))
                .OrderBy(robot => robot.Value.StoredName, StringComparer.Ordinal)
                .Select(robot => new
                {
                    id = robot.Key,
                    name = $"custom-prefix-{robot.Value.StoredName}",
                    permissions = new[] { new { @namespace = projectId == 0 ? "/" : _projects[projectId] } },
                }),
            page,
            pageSize);
    }

    private HttpResponseMessage DeleteRobot(long id)
    {
        BeforeRobotDeletion?.Invoke(id);
        return new HttpResponseMessage(_robots.Remove(id) ? HttpStatusCode.OK : HttpStatusCode.NotFound);
    }

    private static bool NameMatches(string storedName, string pattern) => pattern[0] == '~'
        ? storedName.Contains(pattern[1..], StringComparison.OrdinalIgnoreCase)
        : string.Equals(storedName, pattern, StringComparison.Ordinal);

    private static HttpResponseMessage Page<T>(
        IEnumerable<T> items,
        string page,
        string pageSize)
    {
        var size = (int)ParseNumber(pageSize);
        if (size > MaxPageSize)
            return new HttpResponseMessage(HttpStatusCode.UnprocessableEntity);

        var body = JsonSerializer.Serialize(items.Skip(((int)ParseNumber(page) - 1) * size).Take(size));
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
    }

    private static long ParseNumber(string value) => long.Parse(value, CultureInfo.InvariantCulture);
}
