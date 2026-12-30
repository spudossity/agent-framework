using System.Text.Json;
using AgentSdk.Contracts;
using DependencySteward;

namespace DependencySteward.Tests;

public class StewardSkillTests
{
    private const string NugetPatch = "@@ -1,3 +1,3 @@\n-    <PackageReference Include=\"Newtonsoft.Json\" Version=\"12.0.3\" />\n+    <PackageReference Include=\"Newtonsoft.Json\" Version=\"13.0.1\" />\n";

    private static FakePull NugetPull(string sha = "aaaa1111", int number = 7)
    {
        var pull = new FakePull("spudossity/agent-framework", number, sha);
        pull.Files.Add(new PullFile("src/App/App.csproj", "modified", 1, 1, NugetPatch, false));
        return pull;
    }

    private static StewardSkills Skills(FakeGateway gateway) => new(new GatewayTools(gateway));

    [Fact]
    public async Task PostsOneRiskNoteWithHeadMarker()
    {
        var gateway = new FakeGateway();
        gateway.Pulls.Add(NugetPull());

        var result = await Skills(gateway).TriageAsync(new TriageInput(), CancellationToken.None);

        var posted = Assert.Single(gateway.Posted);
        Assert.StartsWith("<!-- dependency-steward:v1 head=aaaa1111 -->", posted.Body, StringComparison.Ordinal);
        var note = Assert.Single(result.Notes);
        Assert.Equal("aaaa1111", note.HeadSha);
        Assert.Equal("Newtonsoft.Json", Assert.Single(note.Changes).Package);
        Assert.Equal("major", note.Changes[0].UpdateType);
        Assert.Equal(1, result.Checked);
        Assert.Empty(result.Skipped);
    }

    [Fact]
    public async Task RerunOnSameHeadShaDoesNotPostAgain()
    {
        var gateway = new FakeGateway();
        gateway.Pulls.Add(NugetPull());
        var skills = Skills(gateway);

        await skills.TriageAsync(new TriageInput(), CancellationToken.None);
        var second = await skills.TriageAsync(new TriageInput(), CancellationToken.None);
        var third = await skills.TriageAsync(new TriageInput(), CancellationToken.None);

        Assert.Single(gateway.Posted);
        Assert.Empty(second.Notes);
        Assert.Equal("already_noted", Assert.Single(second.Skipped).Reason);
        Assert.Equal("already_noted", Assert.Single(third.Skipped).Reason);
    }

    [Fact]
    public async Task NoNewHeadsPostsNothing()
    {
        var gateway = new FakeGateway();
        var a = NugetPull("aaaa1111", 7);
        var b = NugetPull("bbbb2222", 8);
        a.Comments.Add(new PullComment(1, "spudossity-dependency-steward[bot]", "<!-- dependency-steward:v1 head=aaaa1111 -->\nold note", DateTimeOffset.UnixEpoch));
        b.Comments.Add(new PullComment(2, "spudossity-dependency-steward[bot]", "<!-- dependency-steward:v1 head=bbbb2222 -->\nold note", DateTimeOffset.UnixEpoch));
        gateway.Pulls.AddRange([a, b]);

        var result = await Skills(gateway).TriageAsync(new TriageInput(), CancellationToken.None);

        Assert.Empty(gateway.Posted);
        Assert.Empty(result.Notes);
        Assert.Equal(2, result.Checked);
        Assert.All(result.Skipped, s => Assert.Equal("already_noted", s.Reason));
        Assert.DoesNotContain("mcp-gateway/osv_query", gateway.ToolsCalled);
    }

    [Fact]
    public async Task NoOpenPullsPostsNothing()
    {
        var gateway = new FakeGateway();

        var result = await Skills(gateway).TriageAsync(new TriageInput(), CancellationToken.None);

        Assert.Empty(gateway.Posted);
        Assert.Equal(0, result.Checked);
        Assert.Empty(result.Notes);
    }

    [Fact]
    public async Task NewHeadShaGetsAFreshNote()
    {
        var gateway = new FakeGateway();
        var pull = NugetPull("aaaa1111");
        pull.Comments.Add(new PullComment(1, "spudossity-dependency-steward[bot]", "<!-- dependency-steward:v1 head=aaaa1111 -->", DateTimeOffset.UnixEpoch));
        gateway.Pulls.Add(pull);
        var skills = Skills(gateway);
        await skills.TriageAsync(new TriageInput(), CancellationToken.None);
        Assert.Empty(gateway.Posted);

        var pushed = NugetPull("cccc3333");
        pushed.Comments.AddRange(pull.Comments);
        gateway.Pulls[0] = pushed;
        var result = await skills.TriageAsync(new TriageInput(), CancellationToken.None);

        var posted = Assert.Single(gateway.Posted);
        Assert.StartsWith("<!-- dependency-steward:v1 head=cccc3333 -->", posted.Body, StringComparison.Ordinal);
        Assert.Single(result.Notes);
    }

    [Fact]
    public async Task OsvHitPutsVulnerabilityInNoteAndHolds()
    {
        var gateway = new FakeGateway();
        gateway.Pulls.Add(NugetPull());
        gateway.Osv[("NuGet", "Newtonsoft.Json", "13.0.1")] = [new OsvVuln("GHSA-xxxx", ["CVE-2026-0001"], "bad", "HIGH", ["13.0.2"])];

        var result = await Skills(gateway).TriageAsync(new TriageInput(), CancellationToken.None);

        var note = Assert.Single(result.Notes);
        var cve = Assert.Single(note.Cves);
        Assert.Equal("GHSA-xxxx", cve.Id);
        Assert.Equal("13.0.2", cve.FixedIn);
        Assert.Equal("high", note.Severity);
        Assert.Equal("hold", note.Recommendation);
        Assert.Contains("GHSA-xxxx", Assert.Single(gateway.Posted).Body, StringComparison.Ordinal);
        Assert.Contains(gateway.Calls, c => c.Tool == "mcp-gateway/osv_query" && c.Args.Contains("\"version\":\"13.0.1\"", StringComparison.Ordinal));
    }

    [Fact]
    public async Task OsvMissLeavesCvesEmptyAndMergeOk()
    {
        var gateway = new FakeGateway();
        gateway.Pulls.Add(NugetPull());

        var result = await Skills(gateway).TriageAsync(new TriageInput(), CancellationToken.None);

        var note = Assert.Single(result.Notes);
        Assert.Empty(note.Cves);
        Assert.Equal("medium", note.Severity);
        Assert.Equal("review_needed", note.Recommendation);
        Assert.Contains("mcp-gateway/osv_query", gateway.ToolsCalled);
        Assert.Contains("No OSV vulnerabilities", Assert.Single(gateway.Posted).Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OsvErrorDoesNotPostANote()
    {
        var gateway = new FakeGateway();
        gateway.Pulls.Add(NugetPull());

        var result = await new StewardSkills(new GatewayTools(new OsvErrorGateway(gateway))).TriageAsync(new TriageInput(), CancellationToken.None);

        Assert.Empty(gateway.Posted);
        Assert.Empty(result.Notes);
        Assert.Contains("osv_query", Assert.Single(result.Failed).Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DryRunReturnsNotesWithoutPosting()
    {
        var gateway = new FakeGateway();
        gateway.Pulls.Add(NugetPull());

        var result = await Skills(gateway).TriageAsync(new TriageInput(DryRun: true), CancellationToken.None);

        Assert.Single(result.Notes);
        Assert.Empty(gateway.Posted);
    }

    [Fact]
    public async Task NonRenovatePullIsSkipped()
    {
        var gateway = new FakeGateway();
        gateway.Pulls.Add(new FakePull("spudossity/docs", 3, "dddd4444", "feature/x", "someone"));

        var result = await Skills(gateway).TriageAsync(new TriageInput(), CancellationToken.None);

        Assert.Equal("not_renovate", Assert.Single(result.Skipped).Reason);
        Assert.Empty(gateway.Posted);
    }

    [Theory]
    [InlineData("spudossity-renovate[bot]", true)]
    [InlineData("app/renovate", false)]
    [InlineData("someone", false)]
    public void RenovateDetection(string author, bool expected) =>
        Assert.Equal(expected, StewardSkills.IsRenovate(author));

    [Fact]
    public async Task RenovateBranchWithNonRenovateAuthorIsSkipped()
    {
        var gateway = new FakeGateway();
        var pull = new FakePull("spudossity/agent-framework", 5, "abab0001", "renovate/spoof", "mallory");
        pull.Files.Add(new PullFile("src/App/App.csproj", "modified", 1, 1, NugetPatch, false));
        gateway.Pulls.Add(pull);

        var result = await Skills(gateway).TriageAsync(new TriageInput(), CancellationToken.None);

        Assert.Equal("not_renovate", Assert.Single(result.Skipped).Reason);
        Assert.Empty(result.Notes);
        Assert.Empty(gateway.Posted);
        Assert.DoesNotContain("mcp-gateway/github_comment_pr", gateway.ToolsCalled);
    }

    [Fact]
    public async Task MarkerFromAnotherAuthorDoesNotCountAsNoted()
    {
        var gateway = new FakeGateway();
        var pull = NugetPull();
        pull.Comments.Add(new PullComment(1, "mallory", "<!-- dependency-steward:v1 head=aaaa1111 -->", DateTimeOffset.UnixEpoch));
        gateway.Pulls.Add(pull);

        var result = await Skills(gateway).TriageAsync(new TriageInput(), CancellationToken.None);

        Assert.Single(result.Notes);
        Assert.Empty(result.Skipped);
        var posted = Assert.Single(gateway.Posted);
        Assert.Equal(2, pull.Comments.Count);
        Assert.StartsWith("<!-- dependency-steward:v1 head=aaaa1111 -->", posted.Body, StringComparison.Ordinal);
    }

    [Fact]
    public void SpecialCharactersAreEscapedInNoteCells()
    {
        var note = new RiskNote("r/x", 1, "abc", "low",
            [new NoteChange("<img src=x> ![a](http://e) #12 ` tick ` c:\\d | pipe", "1.0.0", "1.0.1", "patch", ["a[1].json"])],
            [], [new NoteCve("GHSA-<b>", "p", "LOW", "#3")], "merge_ok", "s");
        var body = RiskNotes.Render(note);

        Assert.DoesNotContain("<img", body, StringComparison.Ordinal);
        Assert.Contains("&lt;img src=x&gt;", body, StringComparison.Ordinal);
        Assert.Contains("!\\[a\\](http://e)", body, StringComparison.Ordinal);
        Assert.Contains("\\#12", body, StringComparison.Ordinal);
        Assert.Contains("\\` tick \\`", body, StringComparison.Ordinal);
        Assert.Contains("c:\\\\d", body, StringComparison.Ordinal);
        Assert.Contains("\\| pipe", body, StringComparison.Ordinal);
        Assert.Contains("a\\[1\\].json", body, StringComparison.Ordinal);
        Assert.Contains("GHSA-&lt;b&gt;", body, StringComparison.Ordinal);
        Assert.Contains("\\#3", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PullClosedBeforePostingIsSkipped()
    {
        var gateway = new FakeGateway();
        var pull = NugetPull();
        gateway.Pulls.Add(pull);
        gateway.CloseOnSecondRead.Add((pull.Repo, pull.Number));

        var result = await Skills(gateway).TriageAsync(new TriageInput(), CancellationToken.None);

        Assert.Empty(gateway.Posted);
        Assert.Empty(result.Notes);
        Assert.Equal("not_open", Assert.Single(result.Skipped).Reason);
    }

    [Fact]
    public async Task ReposInputListsEachRepo()
    {
        var gateway = new FakeGateway();
        gateway.Pulls.Add(NugetPull());
        gateway.Pulls.Add(new FakePull("spudossity/docs", 3, "dddd4444"));

        var output = await Skills(gateway).RunAsync("triage_renovate_prs", JsonDocument.Parse("{\"repos\":[\"spudossity/docs\"]}").RootElement, CancellationToken.None);

        var result = Assert.IsType<TriageResult>(output);
        Assert.Equal(1, result.Checked);
        var listCalls = gateway.Calls.Where(c => c.Tool == "mcp-gateway/github_list_renovate_prs").ToList();
        Assert.Equal("{\"repo\":\"spudossity/docs\"}", Assert.Single(listCalls).Args);
    }

    [Fact]
    public async Task TruncatedCommentsAreNotPostedTo()
    {
        var gateway = new FakeGateway();
        var pull = NugetPull();
        pull.CommentsTruncated = true;
        gateway.Pulls.Add(pull);

        var result = await Skills(gateway).TriageAsync(new TriageInput(), CancellationToken.None);

        Assert.Empty(gateway.Posted);
        Assert.Contains("truncated", Assert.Single(result.Failed).Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ListErrorFailsTheRun()
    {
        var gateway = new FakeGateway { ListError = "github app not configured" };

        var ex = await Assert.ThrowsAsync<GatewayException>(() => Skills(gateway).TriageAsync(new TriageInput(), CancellationToken.None));
        Assert.Contains("github app not configured", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task UnknownSkillAndBadInputAreRejected()
    {
        var skills = Skills(new FakeGateway());
        await Assert.ThrowsAsync<UnknownSkillException>(() => skills.RunAsync("nope", default, CancellationToken.None));
        await Assert.ThrowsAsync<InvalidSkillInputException>(() => skills.RunAsync("triage_renovate_prs", JsonDocument.Parse("{\"dry_run\":\"yes\"}").RootElement, CancellationToken.None));
        await Assert.ThrowsAsync<InvalidSkillInputException>(() => skills.RunAsync("triage_renovate_prs", JsonDocument.Parse("[]").RootElement, CancellationToken.None));
    }

    [Fact]
    public async Task CheckAcrMirrorsComparesTagsAndFindsOpenBumpPr()
    {
        var gateway = new FakeGateway();
        gateway.Files["mirror/images.yaml"] = """
            registry: crspudossity.azurecr.io
            images:
              - source: quay.io/argoproj/argocd:v3.6.7
                target: mirror/quay.io/argoproj/argocd:v3.6.7
              # comment
              - source: ghcr.io/renovatebot/renovate:45.49.0
                target: mirror/ghcr.io/renovatebot/renovate:45.48.4
            """;
        var bump = new FakePull("spudossity/gitops", 12, "eeee5555");
        bump.Files.Add(new PullFile("mirror/images.yaml", "modified", 1, 1, "-  - source: ghcr.io/renovatebot/renovate:45.48.4\n+  - source: ghcr.io/renovatebot/renovate:45.49.0", false));
        gateway.Pulls.Add(bump);

        var output = await Skills(gateway).RunAsync("check_acr_mirrors", JsonDocument.Parse("{}").RootElement, CancellationToken.None);

        var result = Assert.IsType<MirrorResult>(output);
        Assert.Equal(2, result.Mirrors.Count);
        Assert.True(result.Mirrors[0].InSync);
        Assert.Null(result.Mirrors[0].OpenBumpPr);
        Assert.False(result.Mirrors[1].InSync);
        Assert.Equal("45.49.0", result.Mirrors[1].SourceTag);
        Assert.Equal("45.48.4", result.Mirrors[1].TargetTag);
        Assert.Equal(12, result.Mirrors[1].OpenBumpPr);
        Assert.Empty(gateway.Posted);
    }

    [Fact]
    public async Task CheckAcrMirrorsAcceptsRealGitopsConfigShape()
    {
        var gateway = new FakeGateway();
        gateway.Files["mirror/images.yaml"] = """
            # Allowlist of platform images mirrored into crspudossity.azurecr.io.
            registry: crspudossity.azurecr.io
            images:
              - source: quay.io/argoproj/argocd:v3.6.7
                target: mirror/quay.io/argoproj/argocd:v3.6.7
              # redis-ha helm test hook (argocd-redis-ha-configmap-test)
              - source: "mirror.gcr.io/koalaman/shellcheck:v0.11.0" # quoted
                note: extra key
                target: 'mirror/mirror.gcr.io/koalaman/shellcheck:v0.11.0'
              -
                target: mirror/ghcr.io/renovatebot/renovate:45.48.4
                source: ghcr.io/renovatebot/renovate:45.48.4
            """;

        var output = await Skills(gateway).RunAsync("check_acr_mirrors", JsonDocument.Parse("{}").RootElement, CancellationToken.None);

        var result = Assert.IsType<MirrorResult>(output);
        Assert.Equal(3, result.Mirrors.Count);
        Assert.All(result.Mirrors, m => Assert.True(m.InSync));
        Assert.Equal("mirror.gcr.io/koalaman/shellcheck:v0.11.0", result.Mirrors[1].Source);
    }

    [Theory]
    [InlineData(":::not valid yaml[[[")]
    [InlineData("images:\n  - source: a/b:1\n    target mirror/a/b:1")]
    [InlineData("images:\n  - source:a/b:1\n    target: mirror/a/b:1")]
    [InlineData("images:\n  - source: a/b:1\n    target: mirror/a/b:1\n  - source: c/d:1\n    source: c/d:2\n    target: mirror/c/d:1")]
    [InlineData("source: a/b:1\ntarget: mirror/a/b:1")]
    public async Task CheckAcrMirrorsFailsOnMalformedYaml(string yaml)
    {
        var gateway = new FakeGateway();
        gateway.Files["mirror/images.yaml"] = yaml.Replace("\\n", "\n", StringComparison.Ordinal);

        var ex = await Assert.ThrowsAsync<MirrorConfigException>(() => Skills(gateway).RunAsync("check_acr_mirrors", JsonDocument.Parse("{}").RootElement, CancellationToken.None));

        Assert.StartsWith("mirror/images.yaml is malformed at line ", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("images:\n  - source: a/b:1\n    target: mirror/a/b:1\n  - source: quay.io/x/y:2", "mirror/images.yaml entry 2 (quay.io/x/y:2) is missing target")]
    [InlineData("images:\n  - target: mirror/quay.io/x/y:2\n  - source: a/b:1\n    target: mirror/a/b:1", "mirror/images.yaml entry 1 (mirror/quay.io/x/y:2) is missing source")]
    [InlineData("images:\n  - source: a/b:1\n    target:\n", "mirror/images.yaml entry 1 (a/b:1) is missing target")]
    [InlineData("images:\n  - source: \"\"\n    target: mirror/a/b:1", "mirror/images.yaml entry 1 (mirror/a/b:1) is missing source")]
    [InlineData("images:\n  -\n  - source: a/b:1\n    target: mirror/a/b:1", "mirror/images.yaml entry 1 (no source or target) is missing source and target")]
    [InlineData("images:\n  - name: orphan", "mirror/images.yaml entry 1 (no source or target) is missing source and target")]
    public async Task CheckAcrMirrorsFailsOnIncompleteEntryAndNamesIt(string yaml, string expected)
    {
        var gateway = new FakeGateway();
        gateway.Files["mirror/images.yaml"] = yaml.Replace("\\n", "\n", StringComparison.Ordinal);

        var ex = await Assert.ThrowsAsync<MirrorConfigException>(() => Skills(gateway).RunAsync("check_acr_mirrors", JsonDocument.Parse("{}").RootElement, CancellationToken.None));

        Assert.Equal(expected, ex.Message);
    }

    [Theory]
    [InlineData("")]
    [InlineData("# only comments\n")]
    [InlineData("registry: crspudossity.azurecr.io\nimages: []\n")]
    public async Task CheckAcrMirrorsFailsWhenFileHasNoEntries(string yaml)
    {
        var gateway = new FakeGateway();
        gateway.Files["mirror/images.yaml"] = yaml.Replace("\\n", "\n", StringComparison.Ordinal);

        var ex = await Assert.ThrowsAsync<MirrorConfigException>(() => Skills(gateway).RunAsync("check_acr_mirrors", JsonDocument.Parse("{}").RootElement, CancellationToken.None));

        Assert.StartsWith("mirror/images.yaml", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("images:\n  - source: [mirror.gcr.io/grafana/otel-lgtm:0.44.0]\n    target: mirror/mirror.gcr.io/grafana/otel-lgtm:0.44.0", 2)]
    [InlineData("images:\n  - source: mirror.gcr.io/grafana/otel-lgtm:0.44.0\n    target: {repo: mirror/x}", 3)]
    [InlineData("images:\n  - source: \"[a/b:1]\"\n    target: mirror/a/b:1", 2)]
    public async Task CheckAcrMirrorsFailsOnFlowCollectionValue(string yaml, int line)
    {
        var gateway = new FakeGateway();
        gateway.Files["mirror/images.yaml"] = yaml.Replace("\\n", "\n", StringComparison.Ordinal);

        var ex = await Assert.ThrowsAsync<MirrorConfigException>(() => Skills(gateway).RunAsync("check_acr_mirrors", JsonDocument.Parse("{}").RootElement, CancellationToken.None));

        Assert.StartsWith($"mirror/images.yaml is malformed at line {line}: ", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CheckAcrMirrorsFailsOnDuplicateSourceAcrossEntriesAndNamesBoth()
    {
        var gateway = new FakeGateway();
        gateway.Files["mirror/images.yaml"] = """
            images:
              - source: ghcr.io/renovatebot/renovate:45.48.4
                target: mirror/ghcr.io/renovatebot/renovate:45.48.4
              - source: quay.io/argoproj/argocd:v3.6.7
                target: mirror/quay.io/argoproj/argocd:v3.6.7
              - source: ghcr.io/renovatebot/renovate:45.48.4
                target: mirror/ghcr.io/renovatebot/renovate:45.48.4
            """;

        var ex = await Assert.ThrowsAsync<MirrorConfigException>(() => Skills(gateway).RunAsync("check_acr_mirrors", JsonDocument.Parse("{}").RootElement, CancellationToken.None));

        Assert.Equal("mirror/images.yaml entries 1 and 3 have duplicate source ghcr.io/renovatebot/renovate:45.48.4", ex.Message);
    }

    [Theory]
    [InlineData("1.2.3", "2.0.0", "major")]
    [InlineData("1.2.3", "1.3.0", "minor")]
    [InlineData("1.2.3", "1.2.4", "patch")]
    [InlineData("v1.2.3", "v1.2.3", "pin")]
    [InlineData(null, "1.2.3", "pin")]
    [InlineData("abc", "def", "pin")]
    [InlineData("sha256:aa", "sha256:bb", "digest")]
    public void UpdateTypes(string? from, string to, string expected) => Assert.Equal(expected, Changes.UpdateType(from, to));

    [Fact]
    public void ParsesChangesAcrossEcosystems()
    {
        var files = new List<PullFile>
        {
            new("package.json", "modified", 1, 1, "-    \"left-pad\": \"^1.0.0\",\n+    \"left-pad\": \"^1.1.0\",", false),
            new("requirements.txt", "modified", 1, 1, "-requests==2.0.0\n+requests==3.0.0", false),
            new("go.mod", "modified", 1, 1, "-\tgithub.com/x/y v1.0.0\n+\tgithub.com/x/y v1.1.0", false),
            new(".github/workflows/ci.yml", "modified", 1, 1, "-      - uses: actions/checkout@v4\n+      - uses: actions/checkout@v5", false),
            new("Dockerfile", "modified", 1, 1, "-FROM mcr.microsoft.com/dotnet/sdk:9.0\n+FROM mcr.microsoft.com/dotnet/sdk:10.0", false),
            new("README.md", "modified", 1, 1, null, false),
        };

        var changes = Changes.Parse(files);

        Assert.Contains(changes, c => c.Ecosystem == "npm" && c.Package == "left-pad" && c.UpdateType == "minor");
        Assert.Contains(changes, c => c.Ecosystem == "PyPI" && c.Package == "requests" && c.UpdateType == "major");
        Assert.Contains(changes, c => c.Ecosystem == "Go" && c.Package == "github.com/x/y");
        Assert.Contains(changes, c => c.Ecosystem == "GitHub Actions" && c.Package == "actions/checkout");
        Assert.Contains(changes, c => c.Ecosystem == "Docker" && c.To == "10.0");
    }

    [Fact]
    public async Task PatchBumpWithOsvMissIsLowAndMergeOk()
    {
        var gateway = new FakeGateway();
        var pull = new FakePull("spudossity/agent-framework", 9, "ffff6666");
        pull.Files.Add(new PullFile("src/App/App.csproj", "modified", 1, 1, "-    <PackageReference Include=\"Serilog\" Version=\"4.0.0\" />\n+    <PackageReference Include=\"Serilog\" Version=\"4.0.1\" />\n", false));
        gateway.Pulls.Add(pull);

        var result = await Skills(gateway).TriageAsync(new TriageInput(), CancellationToken.None);

        var note = Assert.Single(result.Notes);
        Assert.Equal("patch", Assert.Single(note.Changes).UpdateType);
        Assert.Empty(note.Cves);
        Assert.Equal("low", note.Severity);
        Assert.Equal("merge_ok", note.Recommendation);
    }

    [Fact]
    public async Task MentionsInRenovateSourcedTextAreNeutralizedInTheComment()
    {
        var gateway = new FakeGateway();
        var pull = new FakePull("spudossity/agent-framework", 11, "abab1212", Title: "update @octocat/team", Body: "cc @someone");
        pull.Files.Add(new PullFile("package.json", "modified", 1, 1, "-    \"@scope/pkg\": \"1.0.0\",\n+    \"@scope/pkg\": \"2.0.0-@beta\",", false));
        gateway.Pulls.Add(pull);
        gateway.Osv[("npm", "@scope/pkg", "2.0.0-@beta")] = [new OsvVuln("GHSA-@x", [], "s", "LOW", ["2.0.1"])];

        await Skills(gateway).TriageAsync(new TriageInput(), CancellationToken.None);

        var body = Assert.Single(gateway.Posted).Body;
        Assert.Contains("2.0.0-@\u200Dbeta", body, StringComparison.Ordinal);
        Assert.Contains("GHSA-@\u200Dx", body, StringComparison.Ordinal);
        Assert.DoesNotMatch(new System.Text.RegularExpressions.Regex("@(?!\u200D)"), body);
        Assert.Contains("@\u200Dscope/pkg", body, StringComparison.Ordinal);
    }

    [Fact]
    public void MajorBumpAndBreakingTextRaiseReview()
    {
        var pull = new PullDetail("r/x", 1, "update", "BREAKING CHANGE inside", "open", false, "h", "renovate/x", "main", "spudossity-renovate[bot]", [], DateTimeOffset.UnixEpoch);
        var note = RiskNotes.Build(pull, [new DependencyChange("npm", "p", "1.0.0", "2.0.0", "major", ["package.json"])], []);
        Assert.Equal("medium", note.Severity);
        Assert.Equal("review_needed", note.Recommendation);
        Assert.Equal(["major bump", "PR description mentions breaking"], note.BreakingSignals);
    }

    [Fact]
    public void OversizedNoteFallsBackToShortBodyKeepingMarker()
    {
        var changes = Enumerable.Range(0, 2000).Select(i => new NoteChange("package-" + i, "1.0.0", "1.0.1", "patch", ["a.csproj"])).ToList();
        var note = new RiskNote("r/x", 1, "abc", "low", changes, [], [], "merge_ok", "s|ummary");
        var body = RiskNotes.Render(note);
        Assert.StartsWith("<!-- dependency-steward:v1 head=abc -->", body, StringComparison.Ordinal);
        Assert.Contains("Details omitted", body, StringComparison.Ordinal);
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(body) <= 16384);

        var piped = RiskNotes.Render(note with { Changes = [new NoteChange("a|b", null, "1", "pin", [])] });
        Assert.Contains("a\\|b", piped, StringComparison.Ordinal);
    }
}

internal sealed class OsvErrorGateway(FakeGateway inner) : AgentSdk.Mcp.IMcpToolClient
{
    public async Task<AgentSdk.Contracts.ToolResult> CallToolAsync(string tool, JsonElement arguments, CancellationToken cancellationToken = default)
    {
        if (tool != "mcp-gateway/osv_query")
        {
            return await inner.CallToolAsync(tool, arguments, cancellationToken);
        }
        var text = "{\"vulns\":[],\"error\":\"upstream status 503\"}";
        return new AgentSdk.Contracts.ToolResult { Tool = tool, Content = [JsonSerializer.SerializeToElement(new { type = "text", text })] };
    }
}
