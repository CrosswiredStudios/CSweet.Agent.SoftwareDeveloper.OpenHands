using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using CSweet.Agent.Development;
using CSweet.Agent.SDK;
using CSweet.Agent.Testing;
using CSweet.WorkManagement.Contracts;

namespace CSweet.Agent.SoftwareDeveloper.OpenHands.Tests;

public sealed class Ticket19RecoveryTests
{
    [Theory, Trait("Category", "AgentHarness")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Ticket19_replayed_assignment_preserves_matching_checks_before_sizing(bool changeInputs)
    {
        static T Empty<T>() => JsonSerializer.Deserialize<T>("{}")!;
        var installation = Guid.NewGuid();
        var item = Empty<WorkItem>() with { Id = Guid.NewGuid(), Title = "Restart from game over",
            Development = new(Guid.NewGuid(), "linux", ["Restart"], ["Fresh layout"]) };
        var assignment = Empty<WorkExecutionAssignment>() with
        {
            Scope = "Task", SprintId = Guid.NewGuid(), SprintExecutionId = Guid.NewGuid(), PolicyRevisionId = Guid.NewGuid(),
            StageExecutionId = Guid.NewGuid(), AttemptId = Guid.NewGuid(), BoardId = Guid.NewGuid(), ItemId = item.Id,
            AssignmentRevision = 1, Evidence = [], PriorOutcomes = [], Item = JsonSerializer.SerializeToElement(new {}),
            Input = JsonSerializer.SerializeToElement(new { allowedOutcomeCodes = new[] { "code-published", "blocked" } })
        };
        var id = Guid.NewGuid();
        var root = PlatformGitWorkspaceClient.LocalWorkspacePath(id);
        var workspace = new GitWorkspaceResult(id, item.Id, root, item.Development.RepositoryId, "InternalGit",
            "BranchOnly", new string('a', 40), "Ready", true);
        var platform = new AgentTestRuntime { Resources = new(2048, 8192, 0, ToolchainFingerprint: "guest-1") };
        var commands = Enumerable.Range(1, 8).Select(i => $"node verify.mjs --case-{i}").ToArray();
        Directory.CreateDirectory(root);
        try
        {
            File.WriteAllText(Path.Combine(root, "verify.mjs"), "process.exit(0)");
            var ledger = new WorkspaceValidation();
            ledger.BindCheckpoint(workspace, 1, $"{assignment.StageExecutionId:N}/{item.PlanningRevision}",
                platform.CreateContext("fixture", installation.ToString()), OpenHandsDeveloperProfile.Version, true);
            foreach (var command in commands)
                ledger.Record(command, new("", "", 0, TimeSpan.Zero, false), WorkspaceValidation.SourceFingerprint(root));
            var retained = ledger.Summary(root);
            Assert.NotNull(retained.EnvironmentFingerprint);
            using var source = new MemoryStream();
            ZipFile.CreateFromDirectory(root, source);
            byte[] archive = source.ToArray();
            // The next host starts without the previous runtime's local checkout.
            Directory.Delete(root, true);
            int writes = 0;
            platform.RegisterCapability<WorkItemReference, WorkItem>(WorkManagementCapabilityNames.ItemRead, (_, _) => Task.FromResult(item))
                .RegisterCapability<TeamRosterRequest, TeamRosterResponse>(PlatformCapabilities.TeamRosterRead, (_, _) =>
                    Task.FromResult(new TeamRosterResponse(new AgentTeamContext("fixture", "Team", "Team", 1, "manager", "Producer", [], [], 1, false))))
                .RegisterCapability<WorkBoardReference, WorkBoardDetail>(WorkManagementCapabilityNames.BoardRead,
                    (_, _) => Task.FromResult(new WorkBoardDetail(Empty<WorkBoardSummary>(), [], [])))
                .RegisterCapability<ReadWorkItemCommentsRequest, WorkItemCommentPage>(WorkManagementCapabilityNames.ItemCommentsRead,
                    (_, _) => Task.FromResult(new WorkItemCommentPage([], 1, 20, false, 1)))
                .RegisterCapability<AgentOperatingStateReadRequest, AgentOperatingStateReadResponse>(PlatformCapabilities.AgentOperatingStateRead,
                    (_, _) => Task.FromResult(new AgentOperatingStateReadResponse(null)))
                .RegisterCapability<PrepareGitWorkspaceRequest, GitWorkspaceResult>(GitWorkspaceCapabilities.Prepare,
                    (_, _) => Task.FromResult(workspace with { Path = "/remote" }))
                .RegisterCapability<GitWorkspaceSyncRequest, GitWorkspaceSyncResult>(PlatformGitWorkspaceClient.SyncCapability, (r, _) =>
                {
                    if (r.Direction == "pull") return Task.FromResult(new GitWorkspaceSyncResult(archive) { ResumeSummary = retained });
                    writes++;
                    retained = r.ResumeSummary!;
                    archive = r.Archive!;
                    return Task.FromResult(new GitWorkspaceSyncResult { Checkpoint = new(id, 1, Convert.ToHexStringLower(SHA256.HashData(archive))) });
                });
            var settings = new Dictionary<string, JsonElement> { ["llmProviderId"] = JsonSerializer.SerializeToElement(Guid.NewGuid().ToString()),
                ["llmModel"] = JsonSerializer.SerializeToElement("fixture") };
            for (var pass = 1; pass <= 2; pass++)
            {
                if (pass == 2 && changeInputs) platform.Resources = platform.Resources! with { ToolchainFingerprint = "guest-2" };
                var host = new AgentTestHost(new OpenHandsDeveloperAgent(), platform, businessId: "fixture", installationId: installation.ToString());
                Assert.True((await host.ApplyConfigurationAsync(new(installation, "1.0", settings, settings.Keys.ToArray(), 1, "fixture"))).Succeeded);
                var result = await host.ExecuteCapabilityAsync(WorkManagementCapabilityNames.ExecutionRun, assignment);
                Assert.True(writes == pass, result.Error ?? result.Value?.ToString());
                Assert.NotNull(retained);
                if (pass == 2 && changeInputs) Assert.Empty(retained.Validations);
                else Assert.Equal(commands, retained.Validations.Select(v => v.Command));
            }
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }
}
