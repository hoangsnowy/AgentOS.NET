// Is a ticket done? Asked for dependencies the board doesn't list. GitHub numbers issues and pull requests together, so
// the answer covers both; Jira goes by its status category, Azure DevOps by the process templates' closed states.

using System;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using AgentOs.Domain.Workspaces;
using AgentOs.Modules.Integration.Sources;
using Octokit;
using Octokit.Internal;
using Shouldly;
using Xunit;

namespace AgentOs.Tests.Integration;

public sealed class TicketDoneTests
{
    [Theory]
    [InlineData("""{"number":122,"state":"closed"}""", true)]
    [InlineData("""{"number":125,"state":"open"}""", false)]
    [InlineData("""{"number":130,"state":"closed","pull_request":{"url":"https://api.github.com/repos/o/r/pulls/130","merged_at":"2026-11-03T03:22:37Z"}}""", true)]
    [InlineData("""{"number":131,"state":"closed","pull_request":{"url":"https://api.github.com/repos/o/r/pulls/131","merged_at":null}}""", false)]
    [InlineData("""{"number":132,"state":"open","pull_request":{"url":"https://api.github.com/repos/o/r/pulls/132","merged_at":null}}""", false)]
    public void GitHub_ClosedIssueOrMergedPullRequest_IsDone(string json, bool done) =>
        GitHubSourceProvider.IsDone(new SimpleJsonSerializer().Deserialize<Issue>(json)).ShouldBe(done);

    [Theory]
    [InlineData("Released", "done", true)]          // the team's own name for it: the category decides
    [InlineData("In Progress", "indeterminate", false)]
    public async Task Jira_GoesByTheStatusCategory(string status, string category, bool done)
    {
        var handler = new RecordingHandler().On(HttpMethod.Get, "/rest/api/3/issue/SHOP-11",
            "{\"key\":\"SHOP-11\",\"fields\":{\"status\":{\"name\":\"" + status + "\",\"statusCategory\":{\"key\":\"" + category + "\"}}}}");
        var jira = new JiraSourceProvider(new HandlerHttpClientFactory(handler));

        (await jira.IsTicketDoneAsync(Ticket(TrackerFixtures.Jira, SourceProviderKind.Jira), 11)).ShouldBe(done);
        handler.Requests.ShouldHaveSingleItem().Url.Query.ShouldBe("?fields=status");
    }

    [Theory]
    [InlineData("Closed", true)]
    [InlineData("Active", false)]
    public async Task AzureDevOps_GoesByTheClosedStates(string state, bool done)
    {
        var handler = new RecordingHandler().On(HttpMethod.Get, "/_apis/wit/workitems/41", "{\"id\":41,\"fields\":{\"System.State\":\"" + state + "\"}}");
        var ado = new AzureDevOpsSourceProvider(new HandlerHttpClientFactory(handler));

        (await ado.IsTicketDoneAsync(Ticket(TrackerFixtures.Ado, SourceProviderKind.AzureDevOps), 41)).ShouldBe(done);
    }

    [Fact]
    public async Task ATicketThatDoesNotExist_IsUnknown()
    {
        var jira = new JiraSourceProvider(new HandlerHttpClientFactory(
            new RecordingHandler().On(HttpMethod.Get, "/rest/api/3/issue/SHOP-99", "{}", HttpStatusCode.NotFound)));
        var ado = new AzureDevOpsSourceProvider(new HandlerHttpClientFactory(
            new RecordingHandler().On(HttpMethod.Get, "/_apis/wit/workitems/99", "{}", HttpStatusCode.NotFound)));

        (await jira.IsTicketDoneAsync(Ticket(TrackerFixtures.Jira, SourceProviderKind.Jira), 99)).ShouldBeNull();
        (await ado.IsTicketDoneAsync(Ticket(TrackerFixtures.Ado, SourceProviderKind.AzureDevOps), 99)).ShouldBeNull();
        (await new GitHubSourceProvider().IsTicketDoneAsync(Ticket(null, SourceProviderKind.GitHub), 0)).ShouldBeNull();
    }

    private static WorkspaceDescriptor Ticket(TrackerBinding? binding, SourceProviderKind kind) =>
        new(Guid.NewGuid(), "t1", kind, binding?.Site ?? "octo", binding?.Project ?? "shop", null, "main", "token") { Tracker = binding };
}
