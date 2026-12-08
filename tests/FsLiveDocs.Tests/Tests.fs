namespace FsLiveDocs.Tests

open System
open System.IO
open System.Text.RegularExpressions
open Xunit
open Reified
open FsLiveDocs.Core
open FsLiveDocs.Core.Schema
open FsLiveDocs.Cli
open FsLiveDocs.Runner
open FsLiveDocs.Renderer

module ConsoleOutputTests =

    [<Theory>]
    [<InlineData(true, true, false)>]
    [<InlineData(true, false, true)>]
    [<InlineData(false, false, false)>]
    let ``redirected output disables interactive rendering`` requested outputRedirected expected =
        Assert.Equal(expected, ConsoleOutput.shouldUseInteractive requested outputRedirected)

module PreviewWatcherTests =

    [<Theory>]
    [<InlineData(".dll")>]
    [<InlineData(".xml")>]
    let ``watcher rebuilds when a configured project output changes`` extension =
        let root = Path.Combine(Path.GetTempPath(), "fslivedocs-watcher-" + Guid.NewGuid().ToString("N"))
        let outputDirectory = Path.Combine(root, "artifacts", "bin", "Example", "debug", "net10.0")
        Directory.CreateDirectory(outputDirectory) |> ignore
        let outputFile = Path.Combine(outputDirectory, "Example" + extension)
        File.WriteAllText(outputFile, "output v1")
        let rebuilt = Threading.Tasks.TaskCompletionSource<unit>(Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously)
        let watchers = PreviewWatcher.start root Set.empty [ outputFile ] (fun () -> rebuilt.TrySetResult(()) |> ignore)

        try
            File.WriteAllText(outputFile, "output v2")
            Assert.True(rebuilt.Task.Wait(TimeSpan.FromSeconds 10.0), "The project output change did not trigger a preview rebuild.")
        finally
            for watcher in watchers do watcher.Dispose()
            Directory.Delete(root, true)

/// Codecs shared by fixtures across this file that write or read the JSON a persisted release
/// artifact is schema-pinned to. Every test builds these bytes by hand rather than going through
/// `ReleaseCapsule`/`History`'s own write paths, so it needs the same codec those paths use.
module private Codecs =
    let semanticToken = Json.compile SemanticSchema.semanticToken
    let semanticArtifact = Json.compile SemanticSchema.semanticDocumentationArtifact
    let apiModelArtifact = Json.compile ApiSchema.apiModelArtifact
    let historyManifest = Json.compile HistorySchema.historyManifest
    let releaseCapsuleManifest = Json.compile ReleaseSchema.releaseCapsuleManifest

module AnalysisCacheTests =

    let private pageKeyWith setId project framework compiler source prelude blocks =
        AnalysisCache.pageKey "compiler|project|package" setId project framework compiler source prelude blocks

    let private pageKey () =
        pageKeyWith "docs" "/work/A.fsproj" (Some "net10.0") "compiler-input" "first.md" "open Example" [ "first#0|aaa" ]

    [<Fact>]
    let ``changing one page preserves another page semantic cache identity`` () =
        let first = pageKey ()
        let second = pageKeyWith "docs" "/work/A.fsproj" (Some "net10.0") "compiler-input" "second.md" "open Example" [ "second#0|bbb" ]
        let changedFirst = pageKeyWith "docs" "/work/A.fsproj" (Some "net10.0") "compiler-input" "first.md" "open Example" [ "first#0|changed" ]
        let unchangedSecond = pageKeyWith "docs" "/work/A.fsproj" (Some "net10.0") "compiler-input" "second.md" "open Example" [ "second#0|bbb" ]

        Assert.False(String.Equals(first, changedFirst, StringComparison.Ordinal))
        Assert.Equal<string>(second, unchangedSecond)

    [<Fact>]
    let ``page identity covers set project framework compiler input prelude and source`` () =
        let baseline = pageKey ()
        let mutations =
            [ pageKeyWith "other-docs" "/work/A.fsproj" (Some "net10.0") "compiler-input" "first.md" "open Example" [ "first#0|aaa" ]
              pageKeyWith "docs" "/work/B.fsproj" (Some "net10.0") "compiler-input" "first.md" "open Example" [ "first#0|aaa" ]
              pageKeyWith "docs" "/work/A.fsproj" (Some "net8.0") "compiler-input" "first.md" "open Example" [ "first#0|aaa" ]
              pageKeyWith "docs" "/work/A.fsproj" None "compiler-input" "first.md" "open Example" [ "first#0|aaa" ]
              pageKeyWith "docs" "/work/A.fsproj" (Some "net10.0") "different-compiler-input" "first.md" "open Example" [ "first#0|aaa" ]
              pageKeyWith "docs" "/work/A.fsproj" (Some "net10.0") "compiler-input" "other.md" "open Example" [ "first#0|aaa" ]
              pageKeyWith "docs" "/work/A.fsproj" (Some "net10.0") "compiler-input" "first.md" "" [ "first#0|aaa" ]
              pageKeyWith "docs" "/work/A.fsproj" (Some "net10.0") "compiler-input" "first.md" "open Example" [ "first#0|changed" ]
              pageKeyWith "docs" "/work/A.fsproj" (Some "net10.0") "compiler-input" "first.md" "open Example" [] ]
        Assert.All(mutations, fun mutation -> Assert.NotEqual<string>(baseline, mutation))
        Assert.Equal<string>(baseline, pageKey ())
        Assert.NotEqual<string>(
            pageKeyWith "docs" "/work/A.fsproj" None "compiler-input" "first.md" "open Example" [ "first#0|aaa" ],
            pageKeyWith "docs" "/work/A.fsproj" (Some "") "compiler-input" "first.md" "open Example" [ "first#0|aaa" ])

    [<Fact>]
    let ``artifact identity is derived from ordered page identities`` () =
        let first = pageKey ()
        let second = pageKeyWith "docs" "/work/A.fsproj" (Some "net10.0") "compiler-input" "second.md" "open Example" [ "second#0|bbb" ]
        let baseline = AnalysisCache.artifactKey "common" "default-prelude" [ first; second ]
        Assert.Equal<string>(baseline, AnalysisCache.artifactKey "common" "default-prelude" [ first; second ])
        Assert.NotEqual<string>(baseline, AnalysisCache.artifactKey "common" "other-prelude" [ first; second ])
        Assert.NotEqual<string>(baseline, AnalysisCache.artifactKey "common" "default-prelude" [ second; first ])
        Assert.NotEqual<string>(baseline, AnalysisCache.artifactKey "common" "default-prelude" [ first ])

    [<Fact>]
    let ``documentation changes preserve project extraction identity but invalidate verification`` () =
        let projectBefore = AnalysisCache.projectKey "schema|extractor" "project-source-hash"
        let projectAfter = AnalysisCache.projectKey "schema|extractor" "project-source-hash"
        let verificationBefore = AnalysisCache.verificationKey "extractor" "docs-a" "prelude" [ projectBefore ]
        let verificationAfter = AnalysisCache.verificationKey "extractor" "docs-b" "prelude" [ projectAfter ]

        Assert.Equal<string>(projectBefore, projectAfter)
        Assert.False(String.Equals(verificationBefore, verificationAfter, StringComparison.Ordinal))

module ExecutionCacheTests =

    [<Fact>]
    let ``execution cache identity changes with any input`` () =
        let key = ExecutionCache.key [ "tool"; "project-inputs"; "assembly"; "block"; "content" ]
        Assert.Equal<string>(key, ExecutionCache.key [ "tool"; "project-inputs"; "assembly"; "block"; "content" ])
        Assert.NotEqual<string>(key, ExecutionCache.key [ "tool"; "project-inputs"; "assembly"; "block"; "changed" ])
        Assert.Null(ExecutionCache.tryRead (ExecutionCache.key [ Guid.NewGuid().ToString "N" ]))

    [<Fact>]
    let ``execution cache stores and returns a passing output`` () =
        let key = ExecutionCache.key [ "test"; Guid.NewGuid().ToString "N" ]
        Assert.Null(ExecutionCache.tryRead key)
        ExecutionCache.write key "val it: int = 42"
        Assert.Equal(Some "val it: int = 42", ExecutionCache.tryRead key)

module BuildStateTests =

    let private withTempDirectory action =
        let root = Path.Combine(Path.GetTempPath(), "fslivedocs-build-state-" + Guid.NewGuid().ToString("N"))
        Directory.CreateDirectory(root) |> ignore
        try action root
        finally Directory.Delete(root, true)

    [<Fact>]
    let ``saved build state makes an unchanged restart a no-op`` () =
        withTempDirectory (fun root ->
            Directory.CreateDirectory(Path.Combine(root, "docs")) |> ignore
            File.WriteAllText(Path.Combine(root, "docs", "index.md"), "# Home")
            Directory.CreateDirectory(Path.Combine(root, "output")) |> ignore
            File.WriteAllText(Path.Combine(root, "output", "index.html"), "built")

            let state = BuildState.capture root "build|light" [ "docs" ]
            BuildState.save root state

            Assert.True(BuildState.isCurrent root "build|light" [ "docs" ]))

    [<Fact>]
    let ``source change invalidates saved build state but cache writes do not`` () =
        withTempDirectory (fun root ->
            Directory.CreateDirectory(Path.Combine(root, "docs")) |> ignore
            let page = Path.Combine(root, "docs", "index.md")
            File.WriteAllText(page, "# Home")
            Directory.CreateDirectory(Path.Combine(root, "output")) |> ignore
            File.WriteAllText(Path.Combine(root, "output", "index.html"), "built")
            BuildState.capture root "build|light" [ "docs" ] |> BuildState.save root

            Directory.CreateDirectory(Path.Combine(root, ".livedocs", "cache")) |> ignore
            File.WriteAllText(Path.Combine(root, ".livedocs", "cache", "new.json"), "cache")
            Assert.True(BuildState.isCurrent root "build|light" [ "docs" ])

            Directory.CreateDirectory(Path.Combine(root, "src")) |> ignore
            File.WriteAllText(Path.Combine(root, "src", "unrelated.cs"), "class Unrelated {}")
            Assert.True(BuildState.isCurrent root "build|light" [ "docs" ])

            File.AppendAllText(page, " changed")
            Assert.False(BuildState.isCurrent root "build|light" [ "docs" ]))

    [<Fact>]
    let ``content hashes detect edits hidden behind unchanged metadata`` () =
        withTempDirectory (fun root ->
            Directory.CreateDirectory(Path.Combine(root, "docs")) |> ignore
            let page = Path.Combine(root, "docs", "index.md")
            File.WriteAllText(page, "AAAA")
            Directory.CreateDirectory(Path.Combine(root, "output")) |> ignore
            File.WriteAllText(Path.Combine(root, "output", "index.html"), "built")
            BuildState.capture root "build|light" [ "docs" ] |> BuildState.save root
            let timestamp = File.GetLastWriteTimeUtc page

            File.WriteAllText(page, "BBBB")
            File.SetLastWriteTimeUtc(page, timestamp)

            Assert.False(BuildState.isCurrent root "build|light" [ "docs" ]))

    [<Fact>]
    let ``changes to configured project assemblies and XML docs invalidate build state`` () =
        withTempDirectory (fun root ->
            Directory.CreateDirectory(Path.Combine(root, "output")) |> ignore
            File.WriteAllText(Path.Combine(root, "output", "index.html"), "built")
            let outputDirectory = Path.Combine(root, "artifacts", "bin", "Example", "debug", "net10.0")
            Directory.CreateDirectory(outputDirectory) |> ignore
            let assembly = Path.Combine(outputDirectory, "Example.dll")
            let xml = Path.Combine(outputDirectory, "Example.xml")
            File.WriteAllText(assembly, "assembly v1")
            File.WriteAllText(xml, "xml v1")
            let invocation () = "build|light|outputs:" + PackageExtraction.outputFilesFingerprint [ assembly; xml ]
            let save () = BuildState.capture root (invocation ()) [ "docs" ] |> BuildState.save root

            save ()
            File.WriteAllText(assembly, "assembly v2")
            Assert.False(BuildState.isCurrent root (invocation ()) [ "docs" ])

            save ()
            File.WriteAllText(xml, "xml v2")
            Assert.False(BuildState.isCurrent root (invocation ()) [ "docs" ]))

module ProjectDocumentationTests =

    [<Fact>]
    let ``missing adjacent XML documentation gives the project setting fix`` () =
        let directory = Path.Combine(Path.GetTempPath(), "fslivedocs-project-docs-" + Guid.NewGuid().ToString("N"))
        Directory.CreateDirectory(directory) |> ignore
        let assembly = Path.Combine(directory, "Example.dll")
        File.WriteAllText(assembly, "assembly")

        try
            let warning = PackageExtraction.xmlDocumentationWarning "src/Example.fsproj" assembly
            Assert.Equal<string option>(
                Some "Project src/Example.fsproj has no XML documentation file, so it has no API pages. Set <GenerateDocumentationFile>true</GenerateDocumentationFile> in the project or Directory.Build.props.",
                warning)

            File.WriteAllText(Path.ChangeExtension(assembly, ".xml"), "<doc />")
            Assert.Equal<string option>(None, PackageExtraction.xmlDocumentationWarning "src/Example.fsproj" assembly)
        finally
            Directory.Delete(directory, true)

    [<Fact>]
    let ``warn as error promotes missing XML documentation advice to a build error`` () =
        let warning =
            "Project src/Example.fsproj has no XML documentation file, so it has no API pages. Set <GenerateDocumentationFile>true</GenerateDocumentationFile> in the project or Directory.Build.props."

        let error =
            Assert.Throws<InvalidOperationException>(fun () ->
                Actions.reportMissingXmlDocumentationWarnings true [ warning ])

        Assert.Contains("--warn-as-error", error.Message)
        Assert.Contains("<GenerateDocumentationFile>true</GenerateDocumentationFile>", error.Message)

    [<Fact>]
    let ``init project discovery respects inherited GenerateDocumentationFile settings`` () =
        let root = Path.Combine(Path.GetTempPath(), "fslivedocs-init-projects-" + Guid.NewGuid().ToString("N"))
        Directory.CreateDirectory(root) |> ignore
        File.WriteAllText(
            Path.Combine(root, "Directory.Build.props"),
            "<Project><PropertyGroup><GenerateDocumentationFile>true</GenerateDocumentationFile></PropertyGroup></Project>")
        let createProject name overrideValue =
            let path = Path.Combine(root, name + ".csproj")
            let overrideXml =
                overrideValue
                |> Option.map (fun value -> $"<GenerateDocumentationFile>{value}</GenerateDocumentationFile>")
                |> Option.defaultValue ""
            File.WriteAllText(
                path,
                $"<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework>{overrideXml}</PropertyGroup></Project>")
            path

        let inherited = createProject "Inherited" None
        let disabled = createProject "Disabled" (Some "false")

        try
            Assert.Equal<string list>([ disabled ], Workspace.projectsWithoutGenerateDocumentationFile [ inherited; disabled ])
        finally
            Directory.Delete(root, true)

module WorkspaceInitializationTests =

    [<Theory>]
    [<InlineData(".sln")>]
    [<InlineData(".slnx")>]
    let ``init derives the site name from the sole root solution`` extension =
        let root = Path.Combine(Path.GetTempPath(), "fslivedocs-repo-name-" + Guid.NewGuid().ToString("N"))
        Directory.CreateDirectory(root) |> ignore

        try
            File.WriteAllText(Path.Combine(root, "Example.Library" + extension), "")
            Assert.Equal("Example.Library", Workspace.inferSiteName(root))
        finally
            Directory.Delete(root, true)

    [<Fact>]
    let ``init falls back to the repository folder unless there is one root solution`` () =
        let root = Path.Combine(Path.GetTempPath(), "fslivedocs-repo-name-" + Guid.NewGuid().ToString("N"))
        Directory.CreateDirectory(root) |> ignore

        try
            Assert.Equal(Path.GetFileName(root), Workspace.inferSiteName(root))
            File.WriteAllText(Path.Combine(root, "One.sln"), "")
            File.WriteAllText(Path.Combine(root, "Two.slnx"), "")
            Assert.Equal(Path.GetFileName(root), Workspace.inferSiteName(root))
        finally
            Directory.Delete(root, true)

    [<Fact>]
    let ``init adds the inferred site name without replacing existing config`` () =
        let updated = Workspace.applyDefaultSiteName """{ "projects": ["src/Example.fsproj"] }""" "Example"
        use parsed = System.Text.Json.JsonDocument.Parse updated
        let project = parsed.RootElement.GetProperty("projects").EnumerateArray() |> Seq.head
        Assert.Equal("Example", parsed.RootElement.GetProperty("siteName").GetString())
        Assert.Equal("src/Example.fsproj", project.GetString())

        let existing = Workspace.applyDefaultSiteName """{ "siteName": "Custom", "projects": ["src/Example.fsproj"] }""" "Example"
        use existingParsed = System.Text.Json.JsonDocument.Parse existing
        let existingProject = existingParsed.RootElement.GetProperty("projects").EnumerateArray() |> Seq.head
        Assert.Equal("Custom", existingParsed.RootElement.GetProperty("siteName").GetString())
        Assert.Equal("src/Example.fsproj", existingProject.GetString())

    [<Fact>]
    let ``starter page uses the local tool command for every livedocs example`` () =
        let commands =
            Templates.DocIndex.Split([| '\n'; '\r' |], StringSplitOptions.RemoveEmptyEntries)
            |> Array.map (fun line -> line.Trim())
            |> Array.filter (fun line -> line.StartsWith("livedocs ", StringComparison.Ordinal) || line.StartsWith("dotnet livedocs ", StringComparison.Ordinal))

        Assert.Equal<string array>(
            [| "dotnet livedocs audit"
               "dotnet livedocs build"
               "dotnet livedocs watch --host 127.0.0.1 --port 5000"
               "dotnet livedocs capture --version 1.0.0" |],
            commands)

    [<Theory>]
    [<InlineData(false, true, true)>]
    [<InlineData(true, true, false)>]
    [<InlineData(false, false, false)>]
    let ``init only asks about README when it exists without an index`` indexExists readmeExists expected =
        Assert.Equal(expected, Workspace.shouldAskForReadmeHome indexExists readmeExists)

    [<Theory>]
    [<InlineData(false, true, true, false)>]
    [<InlineData(false, true, false, true)>]
    [<InlineData(true, true, true, false)>]
    let ``init writes a starter index unless README was selected as home`` indexExists readmeExists useReadme expected =
        Assert.Equal(expected, Workspace.shouldWriteStarterIndex indexExists readmeExists useReadme)

    [<Fact>]
    let ``starter page detection stops after the index is edited`` () =
        let directory = Path.Combine(Path.GetTempPath(), "fslivedocs-starter-index-" + Guid.NewGuid().ToString("N"))
        Directory.CreateDirectory(directory) |> ignore
        let indexPath = Path.Combine(directory, "index.md")

        try
            File.WriteAllText(indexPath, Templates.DocIndex)
            Assert.True(Workspace.isUneditedStarterIndex indexPath)

            File.AppendAllText(indexPath, "\nUpdated for this library.\n")
            Assert.False(Workspace.isUneditedStarterIndex indexPath)
        finally
            Directory.Delete(directory, true)

module DocumentationSourceTests =

    let rec private repositoryRoot directory =
        if File.Exists(Path.Combine(directory, "FsLiveDocs.slnx")) then directory
        else
            let parent = Directory.GetParent directory
            if isNull parent then invalidOp "Could not locate the FsLiveDocs repository root."
            repositoryRoot parent.FullName

    [<Fact>]
    let ``installation docs do not pin the first published version`` () =
        let root = repositoryRoot AppContext.BaseDirectory
        let sources =
            Path.Combine(root, "README.md")
            :: (Directory.GetFiles(Path.Combine(root, "docs"), "*.md", SearchOption.AllDirectories) |> Array.toList)
        for path in sources do
            Assert.DoesNotContain("tool install FsLiveDocs --version", File.ReadAllText path)

    [<Fact>]
    let ``getting started guide puts the six setup steps before installation`` () =
        let root = repositoryRoot AppContext.BaseDirectory
        let guide = File.ReadAllText(Path.Combine(root, "docs", "01-introduction.md"))
        let checklistStart = guide.IndexOf("## Start here", StringComparison.Ordinal)
        let installationStart = guide.IndexOf("## Install FsLiveDocs", StringComparison.Ordinal)

        Assert.True(checklistStart >= 0, "The getting-started checklist is missing.")
        Assert.True(installationStart > checklistStart, "The checklist must come before installation.")

        let checklist = guide.Substring(checklistStart, installationStart - checklistStart)
        let requiredSteps =
            [ "Set `<GenerateDocumentationFile>true</GenerateDocumentationFile>` to get API pages."
              "Build the projects before running `dotnet livedocs`, and again after code changes."
              "`docs/index.md` is the home page."
              "`init` sets `siteName` from the solution name or repo folder; change it in `.livedocs/config.json`."
              "Link documentation pages by their real Markdown file names. Links to repository files and folders outside `docs/` use `sourceUrlPattern` and `sourceBranch`, or the legacy GitHub `repoUrl`; without a source URL, the build warns. Use backticks for a plain path."
              "A leading number in a Markdown file name is dropped from its page URL." ]

        let mutable previousPosition = -1
        for step in requiredSteps do
            let position = checklist.IndexOf(step, StringComparison.Ordinal)
            Assert.True(position > previousPosition, $"Missing or out-of-order setup step: {step}")
            previousPosition <- position

    [<Fact>]
    let ``verified examples guide explains open and type scope across page blocks`` () =
        let root = repositoryRoot AppContext.BaseDirectory
        let guide = File.ReadAllText(Path.Combine(root, "docs", "02-guides", "01-verified-examples.md"))
        Assert.Contains("Earlier `open` statements and type declarations are in scope in later blocks on that page.", guide)

module AnnotationContractTests =

    [<Fact>]
    let ``DocScenarioAttribute preserves its public CLR contract`` () =
        let attributeType = typeof<FsLiveDocs.DocScenarioAttribute>
        Assert.True(attributeType.IsSealed)
        Assert.Equal(typeof<Attribute>, attributeType.BaseType)
        Assert.NotNull(attributeType.GetConstructor([| typeof<string> |]))

        let nameProperty = attributeType.GetProperty("Name")
        Assert.Equal(typeof<string>, nameProperty.PropertyType)
        Assert.True(nameProperty.CanRead)
        Assert.False(nameProperty.CanWrite)

        let usage = attributeType.GetCustomAttributes(typeof<AttributeUsageAttribute>, false).[0] :?> AttributeUsageAttribute
        Assert.Equal(AttributeTargets.Method, usage.ValidOn)
        Assert.False(usage.AllowMultiple)

module HistoryTests =

    [<Fact>]
    let ``semantic schema two migrates without fabricating example context`` () =
        let block = {
            Id = "guide.md#fsharp-0"; SourceHash = "source"; ContextHash = "context"
            Lines = []; Tooltips = []; Diagnostics = []; ExampleContext = None }
        let artifact = { SchemaVersion = History.SemanticSchemaVersion; Prelude = ""; Pages = [ { SourcePath = "guide.md"; Blocks = [ block ] } ] }
        let root = System.Text.Json.Nodes.JsonNode.Parse(Json.serialize Codecs.semanticArtifact artifact).AsObject()
        root["SchemaVersion"] <- System.Text.Json.Nodes.JsonValue.Create(2)
        root["Pages"].[0].["Blocks"].[0].AsObject().Remove("ExampleContext") |> ignore
        let migrated = History.readSemanticArtifact (root.ToJsonString())
        Assert.Equal(History.SemanticSchemaVersion, migrated.SchemaVersion)
        Assert.Equal(None, migrated.Pages.Head.Blocks.Head.ExampleContext)

    [<Fact>]
    let ``semantic artifact round trips and validates tooltip indexes`` () =
        let path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".semantic.json")
        let block = {
            Id = "guide.md#fsharp-0"; SourceHash = "source"; ContextHash = "context"
            Lines = [ { Tokens = [ { Text = "value"; Kind = SemanticTokenKind.Identifier; Tooltip = Some 0 } ] } ]
            Tooltips = [ { Signature = Some "value: int"; Documentation = Some "A value."; Sections = []; Footer = None; Link = None } ]
            Diagnostics = []; ExampleContext = None
        }
        let artifact = { SchemaVersion = History.SemanticSchemaVersion; Prelude = ""; Pages = [ { SourcePath = "guide.md"; Blocks = [ block ] } ] }
        File.WriteAllText(path, Json.serialize Codecs.semanticArtifact artifact)
        let loaded = History.loadSemanticArtifact (History.sha256 path) path
        Assert.Equal("value", loaded.Pages.Head.Blocks.Head.Lines.Head.Tokens.Head.Text)

        let invalid = { artifact with Pages = [ { SourcePath = "guide.md"; Blocks = [ { block with Lines = [ { Tokens = [ { Text = "bad"; Kind = Identifier; Tooltip = Some 2 } ] } ] } ] } ] }
        File.WriteAllText(path, Json.serialize Codecs.semanticArtifact invalid)
        let error = Assert.Throws<InvalidOperationException>(fun () -> History.loadSemanticArtifact (History.sha256 path) path |> ignore)
        Assert.Contains("invalid tooltip index", error.Message)

    [<Fact>]
    let ``unknown future semantic classifications degrade to plain text`` () =
        let json = "{\"Text\":\"future\",\"Kind\":\"FutureClassification\",\"Tooltip\":null}"
        let token = Json.deserialize Codecs.semanticToken json
        Assert.Equal(SemanticTokenKind.PlainText, token.Kind)

    [<Fact>]
    let ``loadArtifact verifies checksum schema and version`` () =
        let path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".json")
        let package : PackageModel = { Version = "1.2.3"; Entities = []; Scenarios = []; Packages = [] ; Organization = ApiOrganizationModel.empty }
        let artifact : ApiModelArtifact = { SchemaVersion = History.ApiModelSchemaVersion; Package = package }
        File.WriteAllText(path, Json.serialize Codecs.apiModelArtifact artifact)

        let loaded = History.loadArtifact "1.2.3" (History.sha256 path) path
        Assert.Equal("1.2.3", loaded.Version)

        let error = Assert.Throws<InvalidOperationException>(fun () -> History.loadArtifact "1.2.3" (String.replicate 64 "0") path |> ignore)
        Assert.Contains("checksum mismatch", error.Message)

    [<Fact>]
    let ``API artifacts require an explicitly supported schema`` () =
        let path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".json")
        File.WriteAllText(path, """{"SchemaVersion":1,"Package":{"Version":"1.2.3","Entities":[],"Scenarios":[],"Packages":[]}}""")

        let older = Assert.Throws<InvalidOperationException>(fun () -> History.loadArtifact "1.2.3" (History.sha256 path) path |> ignore)
        Assert.Contains("supported versions are 3, 4", older.Message)

        File.WriteAllText(path, """{"SchemaVersion":999,"Package":{"Version":"1.2.3","Entities":[],"Scenarios":[],"Packages":[]}}""")
        let error = Assert.Throws<InvalidOperationException>(fun () -> History.loadArtifact "1.2.3" (History.sha256 path) path |> ignore)
        Assert.Contains("supported versions are 3, 4", error.Message)

    [<Fact>]
    let ``schema 3 API artifacts migrate to schema 4 with no package description`` () =
        let path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".json")
        File.WriteAllText(path, """{"SchemaVersion":3,"Package":{"Version":"1.2.3","Entities":[],"Scenarios":[],"Packages":[{"Name":"Pkg","EntityIds":["Pkg.A"]}]}}""")

        let loaded = History.loadArtifact "1.2.3" (History.sha256 path) path

        Assert.Equal<PackageInfo list>([ { Name = "Pkg"; EntityIds = [ "Pkg.A" ]; Description = None } ], loaded.Packages)

    [<Fact>]
    let ``schema 4 API artifacts round-trip the package description`` () =
        let package : PackageModel =
            { Version = "1.2.3"; Entities = []; Scenarios = []
              Organization = ApiOrganizationModel.empty
              Packages = [ { Name = "Pkg"; EntityIds = []; Description = Some "What it does." } ] }
        let artifact : ApiModelArtifact = { SchemaVersion = History.ApiModelSchemaVersion; Package = package }

        let loaded = History.readApiArtifact (Json.serialize Codecs.apiModelArtifact artifact)

        Assert.Equal<PackageInfo list>(package.Packages, loaded.Package.Packages)

    [<Fact>]
    let ``API artifact stores structured documentation without HTML fields`` () =
        let summary =
            [ {
                  Kind = DocumentationNodeKind.Paragraph
                  Text = None
                  Target = None
                  Language = None
                  Children = [ Documentation.text "Use "; { Documentation.text "value" with Kind = DocumentationNodeKind.InlineCode } ]
              } ]
        let package : PackageModel =
            {
                Organization = ApiOrganizationModel.empty
                Version = "1.2.3"
                Entities = [ { Id = "Sample"; Name = "Sample"; Kind = EntityKind.Module; Summary = summary; Members = []; Examples = []; Entities = [] } ]
                Scenarios = []
                Packages = []
            }
        let artifact : ApiModelArtifact = { SchemaVersion = History.ApiModelSchemaVersion; Package = package }
        let json = Json.serialize Codecs.apiModelArtifact artifact

        Assert.DoesNotContain("Html", json, StringComparison.OrdinalIgnoreCase)
        Assert.DoesNotContain("<p>", json, StringComparison.OrdinalIgnoreCase)
        let loaded = Json.deserialize Codecs.apiModelArtifact json
        Assert.Equal("Use value", Documentation.plainText loaded.Package.Entities.Head.Summary)

    [<Fact>]
    let ``loadManifest requires an entry for the current version`` () =
        let path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".json")
        let manifest : HistoryManifest = {
            SchemaVersion = History.ManifestSchemaVersion
            CurrentVersion = "2.0.0"
            Entries = [ { Version = "1.0.0"; ModelPath = "model.json"; ModelSha256 = "checksum"; SemanticPath = None; SemanticSha256 = None; DocsPath = "docs" } ]
        }
        File.WriteAllText(path, Json.serialize Codecs.historyManifest manifest)

        let error = Assert.Throws<InvalidOperationException>(fun () -> History.loadManifest path |> ignore)
        Assert.Contains("has no manifest entry", error.Message)

    [<Fact>]
    let ``semantic manifest fields must be paired`` () =
        let path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".json")
        let manifest : HistoryManifest = {
            SchemaVersion = History.ManifestSchemaVersion
            CurrentVersion = "1.0.0"
            Entries = [ { Version = "1.0.0"; ModelPath = "model.json"; ModelSha256 = "checksum"; SemanticPath = Some "semantic.json"; SemanticSha256 = None; DocsPath = "docs" } ]
        }
        File.WriteAllText(path, Json.serialize Codecs.historyManifest manifest)
        let error = Assert.Throws<InvalidOperationException>(fun () -> History.loadManifest path |> ignore)
        Assert.Contains("semanticPath and semanticSha256 together", error.Message)

    [<Fact>]
    let ``legacy manifest without semantic fields remains valid`` () =
        let path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".json")
        File.WriteAllText(path, """{"SchemaVersion":1,"CurrentVersion":"1.0.0","Entries":[{"Version":"1.0.0","ModelPath":"model.json","ModelSha256":"checksum","DocsPath":"docs"}]}""")
        let manifest, entries = History.loadManifest path
        Assert.Equal("1.0.0", manifest.CurrentVersion)
        let entry, _, _ = Assert.Single(entries)
        Assert.Equal(None, entry.SemanticPath)
        Assert.Equal(None, entry.SemanticSha256)

module ReleaseCapsuleTests =

    let private site : SiteConfig =
        {
            RepoUrl = None
            SourceUrlPattern = None
            SourceBranch = None
            SiteName = Some "Sample"
            LogoText = None
            LogoPath = None
            LogoDarkPath = None
            LogoThemes = None
            ShowSiteName = Some true
            Stylesheet = None
            HeadHtml = None
            Themes = None
            Navigation = None
            FSharpPrelude = None
            CommentsProvider = None
            ExampleContext = None
            ExampleStatusBadges = None
            BlogFeedFullContent = None
        }

    let private inputs () =
        let package: PackageModel =
            { Version = "1.2.3"
              Entities = []
              Scenarios = []
              Organization = ApiOrganizationModel.empty
              Packages = [] }

        let api: ApiModelArtifact =
            { SchemaVersion = History.ApiModelSchemaVersion
              Package = package }

        let semantic: SemanticDocumentationArtifact =
            { SchemaVersion = History.SemanticSchemaVersion
              Prelude = ""
              Pages = [] }

        let metadata: ContentMetadata =
            ContentMetadata.empty "Home"

        api,
        semantic,
        [ { SourcePath = "index.md"
            SetId = DocsSet.DefaultId
            Metadata = metadata
            Markdown = "# Home\n" } ]

    [<Fact>]
    let ``release capsule is deterministic verified and self-contained`` () =
        let root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))
        Directory.CreateDirectory(root) |> ignore
        let first = Path.Combine(root, "first.zip")
        let second = Path.Combine(root, "second.zip")
        let api, semantic, pages = inputs ()
        let assets = [ "images/logo.txt", Text.Encoding.UTF8.GetBytes("logo") ]

        let firstReport = ReleaseCapsule.create first "abc123" "0.1.0" api semantic site pages assets
        let secondReport = ReleaseCapsule.create second "abc123" "0.1.0" api semantic site pages assets
        Assert.Equal(firstReport.Sha256, secondReport.Sha256)

        let inspected = ReleaseCapsule.inspect first
        Assert.Equal("1.2.3", inspected.Manifest.ProductVersion)
        Assert.Equal("abc123", inspected.Manifest.SourceRevision)
        Assert.Equal(1, inspected.Counts.Pages)
        Assert.Equal(1, inspected.Counts.Assets)
        let acquired =
            ReleaseCapsule.acquire
                root
                (Path.Combine(root, "cache"))
                { Version = "1.2.3"; CapsulePath = Some "first.zip"; CapsuleUrl = None; CapsuleSha256 = firstReport.Sha256 }
        Assert.Equal(Path.GetFullPath first, acquired)

        let docsDir = Path.Combine(root, "materialized")
        let package, loadedSemantic, loadedSite = ReleaseCapsule.materializeContent first docsDir
        Assert.Equal("1.2.3", package.Version)
        Assert.Equal(History.SemanticSchemaVersion, loadedSemantic.SchemaVersion)
        Assert.Equal(Some "Sample", loadedSite.SiteName)
        Assert.Contains("# Home", File.ReadAllText(Path.Combine(docsDir, "index.md")))
        Assert.Equal("logo", File.ReadAllText(Path.Combine(docsDir, "images", "logo.txt")))

        let outputDir = Path.Combine(root, "site")
        let options = { SemanticCode.defaults with Artifact = Some loadedSemantic; Prelude = loadedSemantic.Prelude }
        let pages = ContentProvider.scanDocsWithOptions docsDir docsDir package "" options
        Assert.Equal("Home", pages.Head.Metadata.Title)
        SiteBuilder.build {
            Pages = pages
            Package = package
            Config = loadedSite
            Versions = []
            Theme = "light"
            RootPath = ""
            SiteRootPath = ""
            OutputDir = outputDir
        }
        ContentProvider.copyStaticFiles docsDir outputDir
        Assert.Contains(">Home</h1>", File.ReadAllText(Path.Combine(outputDir, "index.html")))
        Assert.Equal("logo", File.ReadAllText(Path.Combine(outputDir, "images", "logo.txt")))

    [<Fact>]
    let ``release capsule rejects overwrite and unsafe asset paths`` () =
        let root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))
        Directory.CreateDirectory(root) |> ignore
        let path = Path.Combine(root, "release.zip")
        let api, semantic, pages = inputs ()
        ReleaseCapsule.create path "abc123" "0.1.0" api semantic site pages [] |> ignore

        let overwrite = Assert.Throws<InvalidOperationException>(fun () -> ReleaseCapsule.create path "abc123" "0.1.0" api semantic site pages [] |> ignore)
        Assert.Contains("already exists", overwrite.Message)
        let unsafePath = Path.Combine(root, "unsafe.zip")
        let unsafeAsset = Assert.Throws<InvalidOperationException>(fun () -> ReleaseCapsule.create unsafePath "abc123" "0.1.0" api semantic site pages [ "../secret", [| 1uy |] ] |> ignore)
        Assert.Contains("Unsafe", unsafeAsset.Message)

    [<Fact>]
    let ``release history index requires unique entries and a current release`` () =
        let path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".json")
        File.WriteAllText(path, """{"SchemaVersion":1,"CurrentVersion":"2.0.0","Entries":[{"Version":"1.0.0","CapsulePath":"one.zip","CapsuleSha256":"hash"}]}""")
        let missing = Assert.Throws<InvalidOperationException>(fun () -> ReleaseCapsule.loadHistoryIndex path |> ignore)
        Assert.Contains("has no capsule entry", missing.Message)

        File.WriteAllText(path, """{"SchemaVersion":1,"CurrentVersion":"1.0.0","Entries":[{"Version":"1.0.0","CapsulePath":"one.zip","CapsuleSha256":"hash"},{"Version":"1.0.0","CapsulePath":"two.zip","CapsuleSha256":"hash"}]}""")
        let duplicate = Assert.Throws<InvalidOperationException>(fun () -> ReleaseCapsule.loadHistoryIndex path |> ignore)
        Assert.Contains("duplicate versions", duplicate.Message)

        File.WriteAllText(path, """{"SchemaVersion":1,"CurrentVersion":"1.0.0","Entries":[{"Version":"1.0.0","CapsulePath":"one.zip","CapsuleUrl":"https://example.com/one.zip","CapsuleSha256":"0000000000000000000000000000000000000000000000000000000000000000"}]}""")
        let ambiguous = Assert.Throws<InvalidOperationException>(fun () -> ReleaseCapsule.loadHistoryIndex path |> ignore)
        Assert.Contains("exactly one", ambiguous.Message)

    [<Fact>]
    let ``release histories use semantic newest-first ordering`` () =
        let hash = String.replicate 64 "0"
        let entry version = { Version = version; CapsulePath = None; CapsuleUrl = Some $"https://example.com/{version}.zip"; CapsuleSha256 = hash }
        let normalized =
            ReleaseCapsule.normalizeHistoryIndex {
                SchemaVersion = ReleaseCapsule.HistoryIndexSchemaVersion
                CurrentVersion = "1.9.0"
                Entries = [ entry "1.9.0"; entry "1.10.0-beta.2"; entry "1.10.0"; entry "1.10.0-beta.10" ]
            }
        Assert.Equal<string list>([ "1.10.0"; "1.10.0-beta.10"; "1.10.0-beta.2"; "1.9.0" ], normalized.Entries |> List.map _.Version)
        Assert.Equal("1.10.0", normalized.CurrentVersion)

    [<Fact>]
    let ``release history rejects lexical ordering and a stale current version`` () =
        let path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".json")
        let hash = String.replicate 64 "0"
        File.WriteAllText(path, $"""{{"SchemaVersion":1,"CurrentVersion":"1.9.0","Entries":[{{"Version":"1.9.0","CapsuleUrl":"https://example.com/1.9.0.zip","CapsuleSha256":"{hash}"}},{{"Version":"1.10.0","CapsuleUrl":"https://example.com/1.10.0.zip","CapsuleSha256":"{hash}"}}]}}""")
        let error = Assert.Throws<InvalidOperationException>(fun () -> ReleaseCapsule.loadHistoryIndex path |> ignore)
        Assert.Contains("newest-first", error.Message)

    [<Fact>]
    let ``history output verification checks entry points switcher order and local links`` () =
        let root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))
        let historical = Path.Combine(root, "history", "1.9.0")
        Directory.CreateDirectory(historical) |> ignore
        let hash = String.replicate 64 "0"
        let indexPath = Path.Combine(root, "history.json")
        let index : ReleaseHistoryIndex = {
            SchemaVersion = ReleaseCapsule.HistoryIndexSchemaVersion
            CurrentVersion = "1.10.0"
            Entries =
                [ { Version = "1.10.0"; CapsulePath = None; CapsuleUrl = Some "https://example.com/1.10.0.zip"; CapsuleSha256 = hash }
                  { Version = "1.9.0"; CapsulePath = None; CapsuleUrl = Some "https://example.com/1.9.0.zip"; CapsuleSha256 = hash } ]
        }
        ReleaseCapsule.saveHistoryIndex indexPath index
        File.WriteAllText(Path.Combine(root, "index.html"), "<a href=\"guide.html\">Guide</a><span>1.10.0</span><span>1.9.0</span>")
        File.WriteAllText(Path.Combine(root, "guide.html"), "<p>Guide</p>")
        File.WriteAllText(Path.Combine(historical, "index.html"), "<a href=\"../../guide.html\">Guide</a>")
        Assert.Equal(3, ReleaseHistoryCommands.verify indexPath root)
        File.WriteAllText(Path.Combine(root, "index.html"), "<span>1.9.0</span><span>1.10.0</span><a href=\"missing.html\">Missing</a>")
        let error = Assert.Throws<InvalidOperationException>(fun () -> ReleaseHistoryCommands.verify indexPath root |> ignore)
        Assert.Contains("links do not resolve", error.Message)

    [<Fact>]
    let ``history verification checks documentation-set entry point identity`` () =
        // Every documentation-set link target is also one of the pages `verify` already scanned
        // (it's an .html file under root, like every local link target), so this specifically
        // exercises gatherVerificationFacts' cached-page-text reuse for set-link targets, not a
        // fresh read -- proving the cache key (a resolved target path) actually matches how that
        // same page's path was enumerated.
        let root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))
        let setDirectory = Path.Combine(root, "sets", "foo")
        Directory.CreateDirectory(setDirectory) |> ignore
        let hash = String.replicate 64 "0"
        let indexPath = Path.Combine(root, "history.json")
        ReleaseCapsule.saveHistoryIndex indexPath {
            SchemaVersion = ReleaseCapsule.HistoryIndexSchemaVersion
            CurrentVersion = "1.0.0"
            Entries = [ { Version = "1.0.0"; CapsulePath = None; CapsuleUrl = Some "https://example.com/1.0.0.zip"; CapsuleSha256 = hash } ]
        }
        File.WriteAllText(
            Path.Combine(root, "index.html"),
            "<span>1.0.0</span><a href=\"sets/foo/index.html\" data-docs-set-link=\"foo\">Foo</a>")
        File.WriteAllText(Path.Combine(setDirectory, "index.html"), "<span data-docs-set-id=\"foo\">Foo</span>")
        Assert.Equal(2, ReleaseHistoryCommands.verify indexPath root)

        File.WriteAllText(Path.Combine(setDirectory, "index.html"), "<span data-docs-set-id=\"wrong\">Foo</span>")
        let error = Assert.Throws<InvalidOperationException>(fun () -> ReleaseHistoryCommands.verify indexPath root |> ignore)
        Assert.Contains("wrong set identity", error.Message)

    [<Fact>]
    let ``history verification reports an unreadable page instead of crashing`` () =
        if not (OperatingSystem.IsWindows()) then
            let root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))
            Directory.CreateDirectory(root) |> ignore
            let hash = String.replicate 64 "0"
            let indexPath = Path.Combine(root, "history.json")
            ReleaseCapsule.saveHistoryIndex indexPath {
                SchemaVersion = ReleaseCapsule.HistoryIndexSchemaVersion
                CurrentVersion = "1.0.0"
                Entries = [ { Version = "1.0.0"; CapsulePath = None; CapsuleUrl = Some "https://example.com/1.0.0.zip"; CapsuleSha256 = hash } ]
            }
            let unreadable = Path.Combine(root, "index.html")
            File.WriteAllText(unreadable, "<span>1.0.0</span>")
            File.SetUnixFileMode(unreadable, UnixFileMode.None)
            try
                let error = Assert.Throws<InvalidOperationException>(fun () -> ReleaseHistoryCommands.verify indexPath root |> ignore)
                Assert.Contains("Could not verify generated pages", error.Message)
                Assert.Contains(unreadable, error.Message)
            finally
                File.SetUnixFileMode(unreadable, UnixFileMode.UserRead ||| UnixFileMode.UserWrite)

    [<Fact>]
    let ``history verification ignores pagefind assets`` () =
        let root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))
        Directory.CreateDirectory(root) |> ignore
        let hash = String.replicate 64 "0"
        let indexPath = Path.Combine(root, "history.json")
        ReleaseCapsule.saveHistoryIndex indexPath {
            SchemaVersion = ReleaseCapsule.HistoryIndexSchemaVersion
            CurrentVersion = "1.0.0"
            Entries = [ { Version = "1.0.0"; CapsulePath = None; CapsuleUrl = Some "https://example.com/1.0.0.zip"; CapsuleSha256 = hash } ]
        }
        File.WriteAllText(Path.Combine(root, "index.html"), "<span>1.0.0</span><link href=\"pagefind/pagefind-ui.css\"><script src=\"pagefind/pagefind-ui.js\"></script>")
        Assert.Equal(1, ReleaseHistoryCommands.verify indexPath root)

    [<Fact>]
    let ``history-sync merges entries from a discovery command`` () =
        let indexPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".json")
        let hash = String.replicate 64 "a"
        let command = ReleaseHistoryCommands.Command $"printf '1.2.0 https://example.com/pkg-1.2.0-livedocs.zip {hash}\\n1.3.0 https://example.com/pkg-1.3.0-livedocs.zip {hash}\\n'"
        let updated = ReleaseHistoryCommands.sync command indexPath None None None
        Assert.Equal<string list>([ "1.3.0"; "1.2.0" ], updated.Entries |> List.map _.Version)
        Assert.Equal("1.3.0", updated.CurrentVersion)
        Assert.All(updated.Entries, fun entry -> Assert.Equal(hash, entry.CapsuleSha256))

    [<Fact>]
    let ``history-add reads its checksum from a sha256 file`` () =
        let root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))
        Directory.CreateDirectory(root) |> ignore
        let capsule = Path.Combine(root, "pkg-1.0.0-livedocs.zip")
        File.WriteAllBytes(capsule, [| 1uy; 2uy; 3uy |])
        let hash = String.replicate 64 "b"
        let shaFile = capsule + ".sha256"
        File.WriteAllText(shaFile, hash.ToUpperInvariant() + "\n")
        let indexPath = Path.Combine(root, "history.json")
        Actions.historyAddAction indexPath "1.0.0" None (Some "https://example.com/pkg-1.0.0-livedocs.zip") None (Some shaFile) |> ignore
        let index = ReleaseCapsule.loadHistoryIndex indexPath
        Assert.Equal(hash, index.Entries.Head.CapsuleSha256)

    [<Fact>]
    let ``history-check rejects a candidate capsule without a version`` () =
        let indexPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".json")
        ReleaseCapsule.saveHistoryIndex indexPath {
            SchemaVersion = ReleaseCapsule.HistoryIndexSchemaVersion
            CurrentVersion = "1.0.0"
            Entries = [ { Version = "1.0.0"; CapsulePath = None; CapsuleUrl = Some "https://example.com/1.0.0.zip"; CapsuleSha256 = String.replicate 64 "0" } ]
        }
        let error = Assert.Throws<InvalidOperationException>(fun () -> Actions.historyCheckAction indexPath (Some "candidate.zip") None "light" 3 |> ignore)
        Assert.Contains("requires --version", error.Message)

    [<Fact>]
    let ``url pattern expansion fills version and tag`` () =
        Assert.Equal(
            "https://h/x/v1.4.0/pkg-1.4.0.zip",
            Actions.expandUrlPattern "https://h/x/{tag}/pkg-{version}.zip" "1.4.0")

module SymbolListerTests =

    [<Fact>]
    let ``Placeholder for new SymbolLister tests`` () =
        // We will add new tests as we verify the FSharp.Formatting integration
        Assert.True(true)

    [<Fact>]
    let ``extractExamples marks transcript and explicit snapshot examples`` () =
        let xml =
            """
            <example name="Transcript">
            > let x = 1;;
            val x: int = 1
            </example>
            <code name="Explicit" language="fsharp" data-livedocs="snapshot">
            let value = 42
            </code>
            """

        let examples = SymbolLister.extractExamples xml
        Assert.Equal(2, examples.Length)
        Assert.True(List.item 0 examples |> fun ex -> ex.IsSnapshotTest)
        Assert.True(List.item 1 examples |> fun ex -> ex.IsSnapshotTest)

    [<Fact>]
    let ``extractExamples removes code wrapper from an example`` () =
        let xml =
            """
            <example>
            <code>
            flow {
                return 42
            }
            </code>
            </example>
            """

        let example = SymbolLister.extractExamples xml |> Assert.Single

        Assert.Equal("flow {\n    return 42\n}", example.Content.Trim())

    [<Fact>]
    let ``extractExamples reads a no-check exclusion and its reason`` () =
        let xml =
            """
            <example name="Fragment" data-livedocs="no-check" reason="Illustrative fragment">
            let partial =
            </example>
            """

        let example = SymbolLister.extractExamples xml |> Assert.Single

        Assert.Equal(Some "Illustrative fragment", example.NoCheckReason)

    [<Fact>]
    let ``extractExamples rejects a no-check exclusion without a reason`` () =
        // An exclusion nobody has to justify is indistinguishable from an oversight, which is why
        // the markdown no-check fence demands the same.
        let xml = """<example name="Fragment" data-livedocs="no-check">let partial =</example>"""

        let error = Assert.Throws<InvalidOperationException>(fun () -> SymbolLister.extractExamples xml |> ignore)

        Assert.Contains("without a non-empty reason", error.Message)

    [<Fact>]
    let ``reconcileUsageSignature replaces placeholders in order, not by their number`` () =
        // FSharp.Formatting numbers placeholders independently of the parameter metadata, so the
        // number carried by a placeholder cannot be trusted to identify which argument it is.
        let usage = "<code><span>run&#32;<span>token&#32;arg2</span></span></code>"

        let reconciled = SymbolLister.reconcileUsageSignature [ "ColdTask operation" ] usage

        Assert.Equal("<code><span>run&#32;<span>token&#32;(ColdTask operation)</span></span></code>", reconciled)

    [<Fact>]
    let ``reconcileUsageSignature keeps a placeholder it has no name for`` () =
        let usage = "<code><span>pass&#32;<span>arg1</span></span></code>"

        Assert.Equal(usage, SymbolLister.reconcileUsageSignature [] usage)

    [<Fact>]
    let ``merge removes empty synthetic Default namespace`` () =
        let child = { Id = "Default.Sample"; Name = "Sample"; Kind = EntityKind.Module; Summary = []; Members = []; Examples = []; Entities = [] }
        let defaultNamespace = { Id = "Default"; Name = "Default"; Kind = EntityKind.Namespace; Summary = []; Members = []; Examples = []; Entities = [ child ] }
        let package = SymbolLister.merge [ { Version = "1.0"; Entities = [ defaultNamespace; child ]; Scenarios = []; Packages = [ { Name = "Example.Package"; EntityIds = [ child.Id ]; Description = None } ] ; Organization = ApiOrganizationModel.empty } ]

        let onlyEntity = Assert.Single(package.Entities)
        Assert.Equal("Default.Sample", onlyEntity.Id)
        Assert.Equal("Sample", onlyEntity.Name)
        Assert.Equal("Example.Package", Assert.Single(package.Packages).Name)

    [<Fact>]
    let ``merge combines entities contributed to the same namespace by multiple packages`` () =
        let coreChild = { Id = "Example.CoreFlow"; Name = "CoreFlow"; Kind = EntityKind.Module; Summary = []; Members = []; Examples = []; Entities = [] }
        let satelliteChild = { Id = "Example.Http"; Name = "Http"; Kind = EntityKind.Module; Summary = []; Members = []; Examples = []; Entities = [] }
        let coreRoot = { Id = "Example"; Name = "Example"; Kind = EntityKind.Namespace; Summary = []; Members = []; Examples = []; Entities = [ coreChild ] }
        let satelliteRoot = { Id = "Example"; Name = "Example"; Kind = EntityKind.Namespace; Summary = []; Members = []; Examples = []; Entities = [ satelliteChild ] }
        let model name root child =
            { Version = "1.0"; Entities = [ root; child ]; Scenarios = []; Packages = [ { Name = name; EntityIds = [ root.Id; child.Id ]; Description = None } ] ; Organization = ApiOrganizationModel.empty }

        let merged = SymbolLister.merge [ model "Example.Core" coreRoot coreChild; model "Example.Http" satelliteRoot satelliteChild ]
        let root = Assert.Single(merged.Entities)

        Assert.Equal<string list>([ "Example.CoreFlow"; "Example.Http" ], root.Entities |> List.map _.Id |> List.sort)

    [<Fact>]
    let ``extractFromProject returns an empty package when no built assembly can be found`` () =
        // The Axial.FileSystem migration rewired dll/xml discovery (bin/artifacts search,
        // existence and timestamp checks) into a single composed Flow. This pins down that the
        // "nothing found" branch still yields the same empty-package fallback it did before the
        // migration, rather than raising, for a project with no build output anywhere nearby.
        let projectPath =
            Path.Combine(Path.GetTempPath(), $"NoBuildOutput-{Guid.NewGuid():N}", "NoBuildOutput.fsproj")

        let package = SymbolLister.extractFromProject projectPath |> Async.RunSynchronously

        Assert.Equal("0.1.0", package.Version)
        Assert.Empty(package.Entities)
        Assert.Empty(package.Scenarios)
        Assert.Empty(package.Packages)

module SourceParametersTests =

    // Line numbers below are 1-based positions in this fixture and matter to the tests.
    let private fixture =
        """namespace Sample

/// <summary>A wrapper.</summary>
/// <remarks>Type documentation an assembly symbol may report as the member's location.</remarks>
type Box<'v> =
    | Box of 'v

/// <summary>Module documentation.</summary>
[<CompilationRepresentation(CompilationRepresentationFlags.ModuleSuffix)>]
module Box =
    /// <summary>Maps.</summary>
    /// <example>
    /// </example>
    let map
        (f: 'v -> 'w)
        (box: Box<'v>)
        : Box<'w> =
        let (Box value) = box
        Box(f value)

    /// <summary>Unwraps.</summary>
    let unwrap (Box value) = value

    let first (a: int) (b: int) = a + b
    let second (c: int) (d: int) = c - d

type Calculator() =
    member _.Add(a: int) = a
    member _.Add(a: int, b: int) = a + b
"""

    let private withFixture (test: string -> unit) =
        let path = Path.Combine(Path.GetTempPath(), $"SourceParameters-{Guid.NewGuid():N}.fs")
        File.WriteAllText(path, fixture)
        try test path finally File.Delete path

    let private query file name containers line arity : SourceParameters.BindingQuery =
        { File = file; Names = [ name ]; Containers = containers; Line = line; Arity = arity }

    [<Fact>]
    let ``recovers named arguments when the reported line is the preceding XML comment`` () =
        withFixture (fun file ->
            // `map` is declared on line 14; the symbol reports the `/// </example>` line above it.
            Assert.Empty(SourceParameters.parameterTexts file 13)
            let texts = SourceParameters.parameterTextsFor (query file "map" [ "Sample"; "BoxModule" ] 13 2)
            Assert.Equal<string list>([ "f"; "box" ], texts))

    [<Fact>]
    let ``recovers named arguments when the reported line is enclosing type or module documentation`` () =
        withFixture (fun file ->
            let fromTypeDocs = SourceParameters.parameterTextsFor (query file "map" [ "Sample"; "Box" ] 4 2)
            let fromModuleDocs = SourceParameters.parameterTextsFor (query file "map" [ "Sample"; "Box" ] 8 2)
            Assert.Equal<string list>([ "f"; "box" ], fromTypeDocs)
            Assert.Equal<string list>([ "f"; "box" ], fromModuleDocs))

    [<Fact>]
    let ``a genuinely destructured argument recovers only its pattern, never a neighbour's name`` () =
        withFixture (fun file ->
            // Reported on its documentation line, directly after `map`'s named arguments.
            let texts = SourceParameters.parameterTextsFor (query file "unwrap" [ "Sample"; "Box" ] 21 1)
            Assert.Equal<string list>([ "Box value" ], texts)
            // A symbol with no matching binding recovers nothing, so the diagnostic still fires.
            Assert.Empty(SourceParameters.parameterTextsFor (query file "missing" [ "Sample"; "Box" ] 21 1)))

    [<Fact>]
    let ``nearby bindings are resolved by identity rather than by the next declaration`` () =
        withFixture (fun file ->
            // Both report the line before `first`; the next binding would be wrong for `second`.
            let first = SourceParameters.parameterTextsFor (query file "first" [ "Sample"; "Box" ] 23 2)
            let second = SourceParameters.parameterTextsFor (query file "second" [ "Sample"; "Box" ] 23 2)
            Assert.Equal<string list>([ "a"; "b" ], first)
            Assert.Equal<string list>([ "c"; "d" ], second))

    [<Fact>]
    let ``overloaded members with the same name are resolved by arity`` () =
        withFixture (fun file ->
            let one = SourceParameters.parameterTextsFor (query file "Add" [ "Sample"; "Calculator" ] 27 1)
            let two = SourceParameters.parameterTextsFor (query file "Add" [ "Sample"; "Calculator" ] 27 2)
            Assert.Equal<string list>([ "a" ], one)
            Assert.Equal<string list>([ "a"; "b" ], two))

module ContentProviderTests =

    let private emptyPackage : PackageModel = { Version = "1.0"; Entities = []; Scenarios = []; Packages = [] ; Organization = ApiOrganizationModel.empty }

    [<Fact>]
    let ``canonical discovery assigns stable ids modes and normalized hashes`` () =
        let markdown = "```fsharp prepare\r\nopen System\r\n```\r\n```fsharp isolated\r\nlet answer = 42\r\n```"
        let blocks = DocumentationDiscovery.discoverMarkdown "docs\\start.md" None markdown

        Assert.Equal<string list>([ "docs/start.md#fsharp-0"; "docs/start.md#fsharp-1" ], blocks |> List.map _.Id)
        Assert.Equal(Prepare, blocks.[0].Mode)
        Assert.Equal(Isolated, blocks.[1].Mode)
        Assert.DoesNotContain("\r", blocks.[0].ExpandedSource)

    [<Fact>]
    let ``transcluded mirror uses expanded fence identities and example context`` () =
        let root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))
        Directory.CreateDirectory(root) |> ignore
        let file = Path.Combine(root, "guide.md")
        File.WriteAllText(Path.Combine(root, "example.fs"), "// <snippet:Answer>\nlet answer = 42\n// </snippet:Answer>")
        let body = "{{< snippet id=\"Answer\" >}}\n\n```fsharp\nlet next = answer + 1\n```"
        File.WriteAllText(file, body)
        let expanded = ContentProvider.expandTransclusions body root emptyPackage
        let blocks = DocumentationDiscovery.discoverMarkdown "guide.md" None expanded
        let semantic (block: DocumentationBlock) =
            let name = if block.Id.EndsWith("0") then "answer" else "next"
            { Id = block.Id; SourceHash = block.SourceHash; ContextHash = DocumentationDiscovery.contextHash "" blocks
              Lines = []; Tooltips = []; Diagnostics = []
              ExampleContext = Some { Requires = []; Types = [ $"val {name}: int" ] } }
        let options = { SemanticCode.defaults with Artifact = Some { SchemaVersion = History.SemanticSchemaVersion; Prelude = ""; Pages = [ { SourcePath = "guide.md"; Blocks = blocks |> List.map semantic } ] } }
        let page = ContentProvider.scanDocsWithOptions root root emptyPackage "" options |> List.exactlyOne
        Assert.DoesNotContain("{{< snippet", page.Markdown)
        Assert.Contains("let answer = 42", page.Markdown)
        Assert.Contains("// val answer: int", page.Markdown)
        Assert.Contains("// val next: int", page.Markdown)

    [<Fact>]
    let ``no-check requires a reason and contradictory modes fail discovery`` () =
        let missing = Assert.Throws<InvalidOperationException>(fun () -> DocumentationDiscovery.discoverMarkdown "guide.md" None "```fsharp no-check\nx\n```" |> ignore)
        Assert.Contains("requires a non-empty reason", missing.Message)
        let contradictory = Assert.Throws<InvalidOperationException>(fun () -> DocumentationDiscovery.discoverMarkdown "guide.md" None "```fsharp run isolated\nx\n```" |> ignore)
        Assert.Contains("Contradictory", contradictory.Message)

    [<Fact>]
    let ``deterministic is only valid with run or transcript`` () =
        let run =
            DocumentationDiscovery.discoverMarkdown "guide.md" None "```fsharp run deterministic\nprintfn \"x\"\n```"
            |> List.head
        Assert.Equal(Run, run.Mode)
        Assert.True(run.Deterministic)

        let transcript =
            DocumentationDiscovery.discoverMarkdown "guide.md" None "```fsharp transcript deterministic\n> 1 + 1;;\nval it: int = 2\n```"
            |> List.head
        Assert.Equal(Transcript, transcript.Mode)
        Assert.True(transcript.Deterministic)

        let plain = DocumentationDiscovery.discoverMarkdown "guide.md" None "```fsharp\nlet a = 1\n```" |> List.head
        Assert.False(plain.Deterministic)

        let invalid = Assert.Throws<InvalidOperationException>(fun () -> DocumentationDiscovery.discoverMarkdown "guide.md" None "```fsharp prepare deterministic\nx\n```" |> ignore)
        Assert.Contains("run or transcript", invalid.Message)

        let noMode = Assert.Throws<InvalidOperationException>(fun () -> DocumentationDiscovery.discoverMarkdown "guide.md" None "```fsharp deterministic\nx\n```" |> ignore)
        Assert.Contains("run or transcript", noMode.Message)

    [<Fact>]
    let ``verification compiles page and isolated units but only executes explicit modes`` () =
        let markdown = "```fsharp\nlet a = 1\n```\n```fsharp run\nprintfn \"run\"\n```\n```fsharp isolated\nlet a = 2\n```\n```fsharp transcript\n> 1 + 1;;\nval it: int = 2\n```\n```fsharp no-check reason=\"pseudocode\"\n...\n```"
        let blocks = DocumentationDiscovery.discoverMarkdown "guide.md" None markdown
        let cases = DocumentationDiscovery.verificationCases "sample.fsproj" "" blocks

        Assert.Equal(4, cases.Length)
        Assert.Equal(2, cases |> List.choose (function Compile unit -> Some unit | _ -> None) |> List.length)
        Assert.Equal(1, cases |> List.choose (function Execute block -> Some block | _ -> None) |> List.length)
        Assert.Equal(1, cases |> List.choose (function ExecuteTranscript block -> Some block | _ -> None) |> List.length)

    [<Fact>]
    let ``generated verification exposes stable cases and honors external execution ownership`` () =
        let markdown = "```fsharp\nlet a = 1\n```\n```fsharp run\nprintfn \"run\"\n```\n```fsharp transcript\n> 1 + 1;;\nval it: int = 2\n```"
        let allCases = DocumentationDiscovery.generatedCases "sample.fsproj" "" "guide.md" markdown Set.empty
        let transcriptId = "guide.md#fsharp-2"
        let generated = DocumentationDiscovery.generatedCases "sample.fsproj" "" "guide.md" markdown (set [ transcriptId ])

        Assert.Equal<string list>(
            [ "guide.md#page"; "guide.md#fsharp-1"; transcriptId ],
            allCases |> List.map _.Id)
        Assert.Equal<string list>(
            [ "guide.md#page"; "guide.md#fsharp-1" ],
            generated |> List.map _.Id)
        Assert.All(generated, fun case ->
            Assert.Equal("sample.fsproj", case.ProjectPath)
            Assert.Equal("guide.md", case.SourcePath)
            Assert.Equal(markdown, case.ExpandedMarkdown))

    [<Fact>]
    let ``snippet modes and example transcripts survive canonical expansion`` () =
        let root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))
        Directory.CreateDirectory(root) |> ignore
        File.WriteAllText(Path.Combine(root, "Sample.fs"), "// <snippet:Partial>\nmissing ...\n// </snippet:Partial>")
        let example = ExampleModel.Create("Session", "> 1 + 1;;\nval it: int = 2", Some "val it: int = 2", None)
        let memberModel = { Id = "M"; Name = "M"; Signature = ""; Parameters = []; ReturnType = ""; Summary = []; Remarks = []; Examples = [ example ]; Location = { File = ""; Line = 1 } }
        let entity = { Id = "E"; Name = "E"; Kind = EntityKind.Module; Summary = []; Members = [ memberModel ]; Examples = []; Entities = [] }
        let package = { emptyPackage with Entities = [ entity ] }
        let expanded =
            ContentProvider.resolveSnippets
                "{{< snippet id=\"Partial\" mode=\"no-check\" reason=\"Excerpt\" >}}\n{{< example id=\"Session\" >}}"
                root package ""
        let blocks = DocumentationDiscovery.discoverMarkdown "guide.md" None expanded
        Assert.Equal(NoCheck "Excerpt", blocks.[0].Mode)
        Assert.Equal(Transcript, blocks.[1].Mode)

    [<Fact>]
    let ``frontmatter selects a documentation project`` () =
        let parsed = ContentProvider.parseFrontMatter "---\ntitle: Browser\nproject: src/Browser/Browser.fsproj\ntargetFramework: net8.0\nplatform: dotnet\n---\nBody"
        Assert.Equal(Some "src/Browser/Browser.fsproj", parsed |> Option.bind (fun (metadata, _) -> metadata.Project))
        Assert.Equal(Some "net8.0", parsed |> Option.bind (fun (metadata, _) -> metadata.TargetFramework))
        Assert.Equal(Some "dotnet", parsed |> Option.bind (fun (metadata, _) -> metadata.Platform))

    [<Fact>]
    let ``applyApiDocs replaces an entity's summary from its docs/api markdown file`` () =
        let root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))
        let apiDir = Path.Combine(root, "api")
        Directory.CreateDirectory(apiDir) |> ignore
        File.WriteAllText(Path.Combine(apiDir, "Example.Math.md"), "Long-form summary for Math.")
        let entity = { Id = "Example.Math"; Name = "Math"; Kind = EntityKind.Module; Summary = []; Members = []; Examples = []; Entities = [] }
        let package = { emptyPackage with Entities = [ entity ] }

        let updated = ContentProvider.applyApiDocs root root package

        let updatedEntity = updated.Entities |> List.exactlyOne
        Assert.NotEmpty(updatedEntity.Summary)

    [<Fact>]
    let ``applyApiDocs is a no-op when the docs/api directory does not exist`` () =
        let root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))
        Directory.CreateDirectory(root) |> ignore
        let entity = { Id = "Example.Math"; Name = "Math"; Kind = EntityKind.Module; Summary = []; Members = []; Examples = []; Entities = [] }
        let package = { emptyPackage with Entities = [ entity ] }

        let updated = ContentProvider.applyApiDocs root root package

        Assert.Equal<PackageModel>(package, updated)

    [<Fact>]
    let ``persisted semantic records render accessible encoded tooltips and reject stale source`` () =
        let markdown = "```fsharp\nlet value = List.head [ \"<safe>\" ]\n```"
        let discovered = DocumentationDiscovery.discoverMarkdown "guide.md" None markdown |> List.head
        let tooltip = { Signature = Some "val value: string"; Documentation = Some "Returns <content>."; Sections = []; Footer = Some "Sample"; Link = None }
        let semantic = {
            Id = discovered.Id
            SourceHash = discovered.SourceHash
            ContextHash = DocumentationDiscovery.contextHash "" [ discovered ]
            Lines = [ { Tokens = [ { Text = discovered.ExpandedSource; Kind = SemanticTokenKind.Identifier; Tooltip = Some 0 } ] } ]
            Tooltips = [ tooltip ]
            Diagnostics = []; ExampleContext = None
        }
        let artifact = { SchemaVersion = History.SemanticSchemaVersion; Prelude = ""; Pages = [ { SourcePath = "guide.md"; Blocks = [ semantic ] } ] }
        let html = SemanticCode.formatFences { SemanticCode.defaults with Artifact = Some artifact } "guide.md" markdown
        Assert.Contains("aria-describedby=", html)
        Assert.Contains("&lt;safe&gt;", html)
        Assert.Contains("Returns &lt;content&gt;.", html)
        Assert.DoesNotContain("Returns <content>.", html)
        Assert.DoesNotContain("<small>Sample</small>", html)
        let error = Assert.Throws<InvalidOperationException>(fun () -> SemanticCode.formatFences { SemanticCode.defaults with Artifact = Some artifact } "guide.md" (markdown.Replace("value", "changed")) |> ignore)
        Assert.Contains("source hash mismatch", error.Message)

    [<Fact>]
    let ``page front matter and site config accept example context opt-out`` () =
        let metadata, _ = ContentProvider.parseFrontMatter "---\ntitle: Quiet\nexampleContext: false\n---\nText" |> Option.get
        Assert.Equal(Some false, metadata.ExampleContext)
        let config = Json.deserialize (Json.compile SiteSchema.siteConfigFile) "{\"exampleContext\":false}"
        Assert.Equal(Some false, config.ExampleContext)
        let badges = Json.deserialize (Json.compile SiteSchema.siteConfigFile) "{\"exampleStatusBadges\":false}"
        Assert.Equal(Some false, badges.ExampleStatusBadges)

    [<Fact>]
    let ``checked example context renders in HTML and Markdown with opt-outs`` () =
        let markdown = "```fsharp\nlet value = 42\n```"
        let block = DocumentationDiscovery.discoverMarkdown "guide.md" None markdown |> List.head
        let context = { Requires = [ { Open = "Example"; Package = Some "Example.Package" } ]; Types = [ "val value: int" ] }
        let semantic = {
            Id = block.Id; SourceHash = block.SourceHash; ContextHash = DocumentationDiscovery.contextHash "" [ block ]
            Lines = [ { Tokens = [ { Text = block.ExpandedSource; Kind = Identifier; Tooltip = None } ] } ]
            Tooltips = []; Diagnostics = []; ExampleContext = Some context }
        let artifact = { SchemaVersion = History.SemanticSchemaVersion; Prelude = ""; Pages = [ { SourcePath = "guide.md"; Blocks = [ semantic ] } ] }
        let options = { SemanticCode.defaults with Artifact = Some artifact }
        let html = SemanticCode.formatFences options "guide.md" markdown
        Assert.Contains("<summary>Requires &amp; types</summary>", html)
        Assert.Contains("Requires: open Example (packages: Example.Package)", html)
        Assert.Contains("val value: int", html)
        let plain = SemanticCode.formatMarkdownFences options "guide.md" markdown
        Assert.Contains("```fsharp\n// Requires: open Example (packages: Example.Package)\n// val value: int\n```", plain)
        Assert.DoesNotContain("Requires &amp; types", SemanticCode.formatFences { options with ExampleContext = false } "guide.md" markdown)
        Assert.DoesNotContain("// Requires:", SemanticCode.formatMarkdownFences { options with ExampleContext = false } "guide.md" markdown)
        let opted = markdown.Replace("```fsharp", "```fsharp no-context")
        Assert.DoesNotContain("Requires &amp; types", SemanticCode.formatFences options "guide.md" opted)
        Assert.DoesNotContain("// Requires:", SemanticCode.formatMarkdownFences options "guide.md" opted)
        let qualifiedOnly = { context with Requires = [ { Open = ""; Package = Some "Example.Package" } ]; Types = [] }
        Assert.Equal([ "Requires: (packages: Example.Package)" ], SemanticCode.contextLines qualifiedOnly)

    [<Fact>]
    let ``persisted semantic records reject changed preparation context and missing blocks`` () =
        let markdown = "```fsharp prepare\nopen System\n```\n\n```fsharp\nlet value = DateTime.UnixEpoch\n```"
        let blocks = DocumentationDiscovery.discoverMarkdown "guide.md" None markdown
        let displayed = blocks.[1]
        let semantic = {
            Id = displayed.Id; SourceHash = displayed.SourceHash
            ContextHash = DocumentationDiscovery.contextHash "" blocks
            Lines = [ { Tokens = [ { Text = displayed.ExpandedSource; Kind = Identifier; Tooltip = None } ] } ]
            Tooltips = []; Diagnostics = []; ExampleContext = None
        }
        let preparation = {
            Id = blocks.[0].Id; SourceHash = blocks.[0].SourceHash
            ContextHash = DocumentationDiscovery.contextHash "" blocks
            Lines = [ { Tokens = [ { Text = blocks.[0].ExpandedSource; Kind = Identifier; Tooltip = None } ] } ]
            Tooltips = []; Diagnostics = []; ExampleContext = None
        }
        let artifact = { SchemaVersion = History.SemanticSchemaVersion; Prelude = ""; Pages = [ { SourcePath = "guide.md"; Blocks = [ preparation; semantic ] } ] }
        let changedPreparation = markdown.Replace("open System", "open System.IO")
        let contextError =
            Assert.Throws<InvalidOperationException>(fun () ->
                SemanticCode.formatFences { SemanticCode.defaults with Artifact = Some artifact } "guide.md" changedPreparation |> ignore)
        Assert.Contains("source hash mismatch", contextError.Message)

        let missingArtifact = { artifact with Pages = [ { SourcePath = "guide.md"; Blocks = [] } ] }
        let missingError =
            Assert.Throws<InvalidOperationException>(fun () ->
                SemanticCode.formatFences { SemanticCode.defaults with Artifact = Some missingArtifact } "guide.md" markdown |> ignore)
        Assert.Contains("missing block", missingError.Message)

    [<Fact>]
    let ``prepare blocks render as inspectable shared setup`` () =
        let markdown = "```fsharp prepare\nopen System\n```\n\n```fsharp\nlet value = DateTime.UnixEpoch\n```"
        let blocks = DocumentationDiscovery.discoverMarkdown "guide.md" None markdown
        let semantic (block: DocumentationBlock) = {
            Id = block.Id; SourceHash = block.SourceHash
            ContextHash = DocumentationDiscovery.contextHash "" blocks
            Lines = [ { Tokens = [ { Text = block.ExpandedSource; Kind = Identifier; Tooltip = None } ] } ]
            Tooltips = []; Diagnostics = []
            ExampleContext = if block.Mode = Page then Some { Requires = [ { Open = "System"; Package = None } ]; Types = [] } else None
        }
        let artifact = { SchemaVersion = History.SemanticSchemaVersion; Prelude = ""; Pages = [ { SourcePath = "guide.md"; Blocks = blocks |> List.map semantic } ] }

        let html = SemanticCode.formatFences { SemanticCode.defaults with Artifact = Some artifact } "guide.md" markdown

        Assert.Contains("<details class=\"livedocs-shared-setup", html)
        Assert.Contains("Show page setup", html)
        Assert.Contains("open System", html)

    [<Fact>]
    let ``schema two setup retains authored opens in HTML and Markdown`` () =
        let markdown = "```fsharp prepare\nopen System.IO\nlet readAll = File.ReadAllText\n```\n\n```fsharp\nlet text = readAll \"file\"\n```"
        let blocks = DocumentationDiscovery.discoverMarkdown "guide.md" None markdown
        let semantic (block: DocumentationBlock) =
            { Id = block.Id; SourceHash = block.SourceHash; ContextHash = DocumentationDiscovery.contextHash "" blocks
              Lines = [ { Tokens = [ { Text = "readAll"; Kind = Identifier; Tooltip = Some 0 } ] } ]
              Tooltips = [ { Signature = None; Documentation = None; Sections = []; Footer = None; Link = None } ]
              Diagnostics = []; ExampleContext = None }
        let artifact = { SchemaVersion = History.SemanticSchemaVersion; Prelude = ""; Pages = [ { SourcePath = "guide.md"; Blocks = blocks |> List.map semantic } ] }
        let root = System.Text.Json.Nodes.JsonNode.Parse(Json.serialize Codecs.semanticArtifact artifact).AsObject()
        root["SchemaVersion"] <- System.Text.Json.Nodes.JsonValue.Create(2)
        for block in root["Pages"].[0].["Blocks"].AsArray() do block.AsObject().Remove("ExampleContext") |> ignore
        let migrated = History.readSemanticArtifact (root.ToJsonString())
        let options = { SemanticCode.defaults with Artifact = Some migrated }
        let html = SemanticCode.formatFences options "guide.md" markdown
        let mirror = SemanticCode.formatMarkdownFences options "guide.md" markdown
        Assert.Contains("Show page setup", html)
        Assert.Contains("System", html)
        Assert.Contains("IO", html)
        Assert.Contains("open System.IO\nlet readAll", mirror)

    [<Fact>]
    let ``run status does not claim execution by build`` () =
        let markdown = "```fsharp run\nprintfn \"hello\"\n```"
        let block = DocumentationDiscovery.discoverMarkdown "guide.md" None markdown |> List.head
        let semantic = { Id = block.Id; SourceHash = block.SourceHash; ContextHash = DocumentationDiscovery.contextHash "" [ block ]; Lines = []; Tooltips = []; Diagnostics = []; ExampleContext = None }
        let options = { SemanticCode.defaults with Artifact = Some { SchemaVersion = History.SemanticSchemaVersion; Prelude = ""; Pages = [ { SourcePath = "guide.md"; Blocks = [ semantic ] } ] } }
        let html = SemanticCode.formatFences options "guide.md" markdown
        let mirror = SemanticCode.formatMarkdownFences options "guide.md" markdown
        Assert.Contains("execution requires test or capture", html)
        Assert.Contains("run by test or capture", mirror)
        Assert.DoesNotContain("run by docs build", html + mirror)

    [<Fact>]
    let ``configured repository prelude is rendered and participates in context validation`` () =
        let markdown = "```fsharp\nlet value = DateTime.UnixEpoch\n```"
        let block = DocumentationDiscovery.discoverMarkdown "guide.md" None markdown |> List.head
        let prelude = "open System"
        let semantic = {
            Id = block.Id; SourceHash = block.SourceHash; ContextHash = DocumentationDiscovery.contextHash prelude [ block ]
            Lines = [ { Tokens = [ { Text = block.ExpandedSource; Kind = Identifier; Tooltip = None } ] } ]; Tooltips = []; Diagnostics = []; ExampleContext = None }
        let artifact = { SchemaVersion = History.SemanticSchemaVersion; Prelude = prelude; Pages = [ { SourcePath = "guide.md"; Blocks = [ semantic ] } ] }

        let html = SemanticCode.formatFences { SemanticCode.defaults with Artifact = Some artifact; Prelude = artifact.Prelude } "guide.md" markdown

        Assert.Contains("Repository F# setup", html)
        Assert.Contains("<span class=\"tok-keyword\">open</span>", html)
        Assert.Contains(">System</span>", html)

    [<Fact>]
    let ``no-check F sharp fences use the shared lexical renderer when an artifact is present`` () =
        let markdown = "```fsharp no-check reason=\"Illustrative\"\nlet incomplete =\n```"
        let artifact = { SchemaVersion = History.SemanticSchemaVersion; Prelude = ""; Pages = [] }
        let formatted = SemanticCode.formatFences { SemanticCode.defaults with Artifact = Some artifact } "guide.fsx" markdown

        Assert.Contains("livedocs-code livedocs-lexical-code", formatted)
        Assert.Contains("<span class=\"tok-keyword\">let</span>", formatted)
        Assert.DoesNotContain("```fsharp", formatted)

    [<Fact>]
    let ``status badges distinguish checked fragments and isolated blocks in both outputs`` () =
        let markdown = "```fsharp\nlet checkedValue = 1\n```\n\n```fsharp no-check reason=\"Illustrative <only>\"\nlet incomplete =\n```\n\n```fsharp isolated\nlet separate = 2\n```"
        let blocks = DocumentationDiscovery.discoverMarkdown "guide.md" None markdown
        let semantic (block: DocumentationBlock) =
            { Id = block.Id; SourceHash = block.SourceHash
              ContextHash = DocumentationDiscovery.contextHash "" (if block.Mode = Isolated then [ block ] else [ blocks.Head ])
              Lines = [ { Tokens = [ { Text = block.ExpandedSource; Kind = Identifier; Tooltip = None } ] } ]
              Tooltips = []; Diagnostics = []; ExampleContext = None }
        let artifact = { SchemaVersion = History.SemanticSchemaVersion; Prelude = ""; Pages = [ { SourcePath = "guide.md"; Blocks = [ semantic blocks.[0]; semantic blocks.[2] ] } ] }
        let options = { SemanticCode.defaults with Artifact = Some artifact }
        let html = SemanticCode.formatFences options "guide.md" markdown
        Assert.Contains(">Verified</span>", html)
        Assert.Contains(">Fragment</span>", html)
        Assert.Contains("Illustrative &lt;only&gt;; not compiled", html)
        Assert.Contains(">Isolated</span>", html)
        Assert.DoesNotContain("livedocs-status", SemanticCode.formatFences { options with StatusBadges = false } "guide.md" markdown)
        let raw = SemanticCode.formatMarkdownFences options "guide.md" markdown
        Assert.Contains("```fsharp\n// [verified by docs build]\nlet checkedValue", raw)
        Assert.Contains("// [fragment: Illustrative <only>; not compiled]", raw)
        Assert.Contains("// [isolated: compiled independently by docs build]", raw)
        Assert.Equal(raw, SemanticCode.formatMarkdownFences { options with StatusBadges = false } "guide.md" markdown)

    [<Fact>]
    let ``fragment reasons drop their closing punctuation in badges and status comments`` () =
        let markdown = "```fsharp no-check reason=\"Shown without its enclosing declaration.\"\nlet incomplete =\n```"
        let artifact = { SchemaVersion = History.SemanticSchemaVersion; Prelude = ""; Pages = [] }
        let options = { SemanticCode.defaults with Artifact = Some artifact }
        let html = SemanticCode.formatFences options "guide.md" markdown
        Assert.Contains("title=\"Fragment: Shown without its enclosing declaration; not compiled\"", html)
        let raw = SemanticCode.formatMarkdownFences options "guide.md" markdown
        Assert.Contains("// [fragment: Shown without its enclosing declaration; not compiled]", raw)

    [<Fact>]
    let ``semantic and lexical F sharp blocks share one code frame contract`` () =
        let markdown = "```fsharp\nlet checkedValue = 1\n```\n\n```fsharp no-check reason=\"Illustrative\"\nlet illustrativeValue = 2\n```"
        let blocks = DocumentationDiscovery.discoverMarkdown "guide.md" None markdown
        let checkedBlock = blocks.[0]
        let semantic = {
            Id = checkedBlock.Id
            SourceHash = checkedBlock.SourceHash
            ContextHash = DocumentationDiscovery.contextHash "" [ checkedBlock ]
            Lines = [ { Tokens = [ { Text = "let"; Kind = Keyword; Tooltip = None }; { Text = " checkedValue = 1"; Kind = PlainText; Tooltip = None } ] } ]
            Tooltips = []
            Diagnostics = []; ExampleContext = None
        }
        let artifact = { SchemaVersion = History.SemanticSchemaVersion; Prelude = ""; Pages = [ { SourcePath = "guide.md"; Blocks = [ semantic ] } ] }

        let html = SemanticCode.formatFences { SemanticCode.defaults with Artifact = Some artifact } "guide.md" markdown

        Assert.Equal(2, Regex.Matches(html, "<pre class=\"code-frame\"><code class=\"language-fsharp\">").Count)
        Assert.Equal(2, Regex.Matches(html, "<span class=\"tok-keyword\">let</span>").Count)
        Assert.Contains("livedocs-code livedocs-semantic-code", html)
        Assert.Contains("livedocs-code livedocs-lexical-code", html)

    [<Fact>]
    let ``semantic formatting without a release artifact is syntax-only`` () =
        let markdown = "```fsharp\nlet answer = 42\n```"
        Assert.Equal(markdown, SemanticCode.formatFences SemanticCode.defaults "guide.md" markdown)

    [<Fact>]
    let ``outputPathFor preserves folders and removes ordering prefixes`` () =
        let path = ContentProvider.outputPathFor "docs" "docs/03-the-flow-type/02-creating-flows.md"
        Assert.Equal("the-flow-type/creating-flows.html", path)

    [<Fact>]
    let ``root README is the homepage only when the docs index is absent`` () =
        let docsDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))
        Directory.CreateDirectory(docsDir) |> ignore
        let readme = Path.Combine(docsDir, "README.md")
        File.WriteAllText(readme, "# Existing documentation")

        try
            let readmeOnly = ContentProvider.scanDocs docsDir docsDir emptyPackage ""
            Assert.Equal("index.html", (Assert.Single readmeOnly).OutputPath)

            File.WriteAllText(Path.Combine(docsDir, "index.md"), "# Explicit home")
            let withIndex = ContentProvider.scanDocs docsDir docsDir emptyPackage ""
            Assert.Equal("readme.html", withIndex |> List.find (fun page -> page.FilePath = readme) |> _.OutputPath)
            Assert.Equal("index.html", withIndex |> List.find (fun page -> page.FilePath.EndsWith("index.md", StringComparison.OrdinalIgnoreCase)) |> _.OutputPath)
        finally
            Directory.Delete(docsDir, true)

    [<Fact>]
    let ``scanDocs resolves local Markdown links through source paths regardless of output casing`` () =
        let docsDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))
        Directory.CreateDirectory(Path.Combine(docsDir, "workflows")) |> ignore
        Directory.CreateDirectory(Path.Combine(docsDir, "MixedCase")) |> ignore
        File.WriteAllText(
            Path.Combine(docsDir, "index.md"),
            "[readme](workflows/README.md) [guide](workflows/Guide.md) [mixed](MixedCase/Page.md)")
        File.WriteAllText(Path.Combine(docsDir, "workflows", "README.md"), "Readme")
        File.WriteAllText(Path.Combine(docsDir, "workflows", "Guide.md"), "Guide")
        File.WriteAllText(Path.Combine(docsDir, "MixedCase", "Page.md"), "Page")

        let home = ContentProvider.scanDocs docsDir docsDir emptyPackage "" |> List.find (fun page -> page.OutputPath = "index.html")

        Assert.Contains("href=\"workflows/readme.html\"", home.ContentHtml)
        Assert.Contains("href=\"workflows/guide.html\"", home.ContentHtml)
        Assert.Contains("href=\"mixedcase/page.html\"", home.ContentHtml)

    [<Fact>]
    let ``scanDocs resolves links using the real number-prefixed Markdown source path`` () =
        let docsDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))
        Directory.CreateDirectory(Path.Combine(docsDir, "adr")) |> ignore
        File.WriteAllText(Path.Combine(docsDir, "index.md"), "[record](adr/0004-trigger-is-the-start-step.md)")
        File.WriteAllText(Path.Combine(docsDir, "adr", "0004-trigger-is-the-start-step.md"), "Record")

        let home = ContentProvider.scanDocs docsDir docsDir emptyPackage "" |> List.find (fun page -> page.OutputPath = "index.html")

        Assert.Contains("href=\"adr/trigger-is-the-start-step.html\"", home.ContentHtml)

    [<Fact>]
    let ``scanDocs rejects a link that only matches the stripped number-prefixed output name`` () =
        let docsDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))
        Directory.CreateDirectory(Path.Combine(docsDir, "adr")) |> ignore
        File.WriteAllText(Path.Combine(docsDir, "index.md"), "[record](adr/trigger-is-the-start-step.md)")
        File.WriteAllText(Path.Combine(docsDir, "adr", "0004-trigger-is-the-start-step.md"), "Record")

        let error = Assert.Throws<InvalidOperationException>(fun () -> ContentProvider.scanDocs docsDir docsDir emptyPackage "" |> ignore)

        Assert.Contains("adr/trigger-is-the-start-step.md", error.Message)
        Assert.Contains("adr/trigger-is-the-start-step.html", error.Message)
        Assert.Contains("adr/0004-trigger-is-the-start-step.md", error.Message)

    [<Fact>]
    let ``scanDocs explains when a broken page link targets a folder`` () =
        let docsDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))
        Directory.CreateDirectory(Path.Combine(docsDir, "guides")) |> ignore
        File.WriteAllText(Path.Combine(docsDir, "index.md"), "[guides](guides/)")

        let error = Assert.Throws<InvalidOperationException>(fun () -> ContentProvider.scanDocs docsDir docsDir emptyPackage "" |> ignore)

        Assert.Contains("guides", error.Message)
        Assert.Contains("folder links are not pages", error.Message)

    [<Fact>]
    let ``scanDocs explains when a repo file link leaves the docs root`` () =
        let repoRoot = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))
        let docsDir = Path.Combine(repoRoot, "docs")
        Directory.CreateDirectory(docsDir) |> ignore
        File.WriteAllText(Path.Combine(repoRoot, "AGENTS.md"), "agent notes")
        File.WriteAllText(Path.Combine(docsDir, "index.md"), "[agents](../AGENTS.md)")
        let diagnostics = ContentProvider.createLinkDiagnostics ()

        ContentProvider.scanDocsWithOptionsAndLinkDiagnostics
            docsDir repoRoot "docs" emptyPackage "" SemanticCode.defaults SiteConfig.empty diagnostics
        |> ignore

        let warning = Assert.Single diagnostics.Warnings
        Assert.Contains("resolves to repository path `AGENTS.md` outside the docs root", warning)
        Assert.Contains("sourceUrlPattern", warning)
        Assert.Empty diagnostics.Errors

    [<Fact>]
    let ``scanDocs rewrites links to repository files and folders with the configured source URL`` () =
        let repoRoot = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))
        let docsDir = Path.Combine(repoRoot, "docs")
        Directory.CreateDirectory(docsDir) |> ignore
        Directory.CreateDirectory(Path.Combine(repoRoot, "src", "Foo")) |> ignore
        File.WriteAllText(Path.Combine(repoRoot, "src", "Foo.cs"), "class Foo {}")
        File.WriteAllText(Path.Combine(repoRoot, "src", "Foo", "README.md"), "Foo")
        File.WriteAllText(Path.Combine(docsDir, "index.md"), "[source](../src/Foo.cs#overview) [folder](../src/Foo/)")
        let siteConfig : SiteConfig =
            { RepoUrl = None
              SourceUrlPattern = Some "https://bitbucket.org/org/repo/src/{branch}/{path}#L{line}"
              SourceBranch = Some "master"
              SiteName = None
              LogoText = None
              LogoPath = None
              LogoDarkPath = None
              LogoThemes = None
              ShowSiteName = None
              Stylesheet = None
              HeadHtml = None
              Themes = None
              Navigation = None
              FSharpPrelude = None
              CommentsProvider = None
              ExampleContext = None
              ExampleStatusBadges = None
              BlogFeedFullContent = None }
        let diagnostics = ContentProvider.createLinkDiagnostics ()

        let pages =
            ContentProvider.scanDocsWithOptionsAndLinkDiagnostics
                docsDir repoRoot "docs" emptyPackage "" SemanticCode.defaults siteConfig diagnostics

        let home = Assert.Single pages
        Assert.Contains("href=\"https://bitbucket.org/org/repo/src/master/src/Foo.cs#overview\"", home.ContentHtml)
        Assert.Contains("href=\"https://bitbucket.org/org/repo/src/master/src/Foo/\"", home.ContentHtml)
        Assert.Empty diagnostics.Errors
        Assert.Empty diagnostics.Warnings

    [<Fact>]
    let ``scanDocs warns when a repository file link has no source URL and supports warn-as-error`` () =
        let repoRoot = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))
        let docsDir = Path.Combine(repoRoot, "docs")
        Directory.CreateDirectory(docsDir) |> ignore
        File.WriteAllText(Path.Combine(repoRoot, "AGENTS.md"), "agent notes")
        File.WriteAllText(Path.Combine(docsDir, "index.md"), "[agents](../AGENTS.md)")
        let diagnostics = ContentProvider.createLinkDiagnostics ()

        ContentProvider.scanDocsWithOptionsAndLinkDiagnostics
            docsDir repoRoot "docs" emptyPackage "" SemanticCode.defaults SiteConfig.empty diagnostics
        |> ignore

        let warning = Assert.Single diagnostics.Warnings
        Assert.Contains("AGENTS.md", warning)
        Assert.Contains("sourceUrlPattern", warning)
        Assert.Throws<InvalidOperationException>(fun () -> ContentProvider.throwLinkWarnings true diagnostics.Warnings) |> ignore
        Assert.Empty diagnostics.Errors

    [<Fact>]
    let ``scanDocs reports every broken local link across all pages`` () =
        let docsDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))
        Directory.CreateDirectory(docsDir) |> ignore
        File.WriteAllText(Path.Combine(docsDir, "index.md"), "[one](missing-one.md) [two](missing-two.md)")
        File.WriteAllText(Path.Combine(docsDir, "guide.md"), "[three](missing-three.md)")

        let error = Assert.Throws<InvalidOperationException>(fun () -> ContentProvider.scanDocs docsDir docsDir emptyPackage "" |> ignore)

        Assert.Contains("missing-one.md", error.Message)
        Assert.Contains("missing-two.md", error.Message)
        Assert.Contains("missing-three.md", error.Message)
        Assert.Equal(3, Regex.Matches(error.Message, "Broken documentation link in").Count)

    [<Fact>]
    let ``captured pages resolve old output-name links while current pages remain strict`` () =
        let docsDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))
        Directory.CreateDirectory(docsDir) |> ignore
        File.WriteAllText(Path.Combine(docsDir, "index.md"), "[guide](guide.md) [missing](missing.md)")
        File.WriteAllText(Path.Combine(docsDir, "01-guide.md"), "# Guide")

        let scan diagnostics =
            ContentProvider.scanDocsWithOptionsAndLinkDiagnostics
                docsDir docsDir "" emptyPackage "" SemanticCode.defaults SiteConfig.empty diagnostics

        let current = ContentProvider.createLinkDiagnostics ()
        scan current |> ignore
        Assert.Equal(2, current.Errors.Count)

        let historical = ContentProvider.createHistoricalLinkDiagnostics ()
        let pages = scan historical
        let home = pages |> List.find (fun page -> page.OutputPath = "index.html")
        Assert.Contains("href=\"guide.html\"", home.ContentHtml)
        Assert.Single historical.Errors |> ignore
        Assert.Contains("missing.md", historical.Errors.[0])

    [<Fact>]
    let ``shared link diagnostics include API and guide pages`` () =
        let docsDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))
        Directory.CreateDirectory(Path.Combine(docsDir, "api")) |> ignore
        File.WriteAllText(Path.Combine(docsDir, "api", "Example.md"), "[api](missing-api.md)")
        File.WriteAllText(Path.Combine(docsDir, "index.md"), "[guide](missing-guide.md)")
        let linkErrors = ResizeArray<string>()

        let package =
            ContentProvider.applyApiDocsWithOptionsAndLinkErrors
                docsDir docsDir emptyPackage SemanticCode.defaults linkErrors
        ContentProvider.scanDocsWithOptionsWithLinkErrors
            docsDir docsDir package "" SemanticCode.defaults linkErrors
        |> ignore

        Assert.Equal(2, linkErrors.Count)
        Assert.Contains("missing-api.md", String.concat "\n" linkErrors)
        Assert.Contains("missing-guide.md", String.concat "\n" linkErrors)

    [<Fact>]
    let ``scanDocs names both source files when number stripping collides`` () =
        let docsDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))
        let adrDir = Path.Combine(docsDir, "adr")
        Directory.CreateDirectory(adrDir) |> ignore
        let numbered = Path.Combine(adrDir, "0001-a.md")
        let plain = Path.Combine(adrDir, "a.md")
        File.WriteAllText(numbered, "Numbered")
        File.WriteAllText(plain, "Plain")

        let error = Assert.Throws<InvalidOperationException>(fun () -> ContentProvider.scanDocs docsDir docsDir emptyPackage "" |> ignore)

        Assert.Contains("Documentation output path collision", error.Message)
        Assert.Contains(numbered, error.Message)
        Assert.Contains(plain, error.Message)

    [<Fact>]
    let ``scanDocs rejects output path collisions`` () =
        let docsDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))
        Directory.CreateDirectory(Path.Combine(docsDir, "01-guides")) |> ignore
        Directory.CreateDirectory(Path.Combine(docsDir, "guides")) |> ignore
        File.WriteAllText(Path.Combine(docsDir, "01-guides", "start.md"), "Start")
        File.WriteAllText(Path.Combine(docsDir, "guides", "start.md"), "Start again")

        let error = Assert.Throws<InvalidOperationException>(fun () -> ContentProvider.scanDocs docsDir docsDir emptyPackage "" |> ignore)
        Assert.Contains("Documentation output path collision", error.Message)

    [<Fact>]
    let ``scanDocs uses section index title and nested output path`` () =
        let docsDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))
        let sectionDir = Path.Combine(docsDir, "01-http")
        Directory.CreateDirectory(sectionDir) |> ignore
        File.WriteAllText(Path.Combine(sectionDir, "_index.md"), "---\ntitle: HTTP\nweight: 1\n---\nSection")
        File.WriteAllText(Path.Combine(sectionDir, "02-client.md"), "Client")

        let pages = ContentProvider.scanDocs docsDir docsDir emptyPackage ""
        Assert.Contains(pages, fun page -> page.OutputPath = "http/index.html" && page.Metadata.Title = "HTTP")
        Assert.Contains(pages, fun page -> page.OutputPath = "http/client.html" && page.Metadata.Title = "Client")
        Assert.All(pages, fun page -> Assert.Equal(1, page.SectionOrder))

    [<Fact>]
    let ``scanDocs rewrites trailing slash links to generated html pages`` () =
        let docsDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))
        let sectionDir = Path.Combine(docsDir, "01-guides", "01-nested")
        Directory.CreateDirectory(sectionDir) |> ignore
        File.WriteAllText(Path.Combine(sectionDir, "_index.md"), "[Details](details/)")
        File.WriteAllText(Path.Combine(sectionDir, "01-details.md"), "Details")

        let pages = ContentProvider.scanDocs docsDir docsDir emptyPackage ""
        let indexPage = pages |> List.find (fun page -> page.OutputPath = "guides/nested/index.html")

        Assert.Contains("href=\"details.html\"", indexPage.ContentHtml)

    [<Fact>]
    let ``scanDocs preserves indented code in syntax-only fallback`` () =
        let docsDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))
        Directory.CreateDirectory(docsDir) |> ignore
        File.WriteAllText(
            Path.Combine(docsDir, "guide.md"),
            "```fsharp\nlet choose value =\n\n    match value with\n    | Some item -> item\n    | None -> 0\n```")

        let page = ContentProvider.scanDocs docsDir docsDir emptyPackage "" |> List.exactlyOne

        Assert.Contains("match value with", page.ContentHtml)
        Assert.Contains("<pre><code class=\"language-fsharp\">", page.ContentHtml)
        Assert.DoesNotContain("&lt;span", page.ContentHtml)
        Assert.DoesNotContain("data-fslivedocs-semantic-placeholder", page.ContentHtml)

    [<Fact>]
    let ``syntax-only fallback uses the same code frame for every F sharp fence`` () =
        let docsDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))
        Directory.CreateDirectory(docsDir) |> ignore
        File.WriteAllText(
            Path.Combine(docsDir, "guide.md"),
            "```fsharp\nlet valid = 42\n```\n\n```fsharp\nlet invalid : MissingType = ...\n```")

        let page = ContentProvider.scanDocs docsDir docsDir emptyPackage "" |> List.exactlyOne

        Assert.Equal(2, Regex.Matches(page.ContentHtml, "<pre><code class=\"language-fsharp\">").Count)

    [<Fact>]
    let ``copyStaticFiles preserves paths and ignores Markdown`` () =
        let testRoot = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))
        let docsDir = Path.Combine(testRoot, "docs")
        let outputDir = Path.Combine(testRoot, "output")
        Directory.CreateDirectory(Path.Combine(docsDir, "content", "img")) |> ignore
        File.WriteAllText(Path.Combine(docsDir, "content", "img", "logo.svg"), "<svg />")
        File.WriteAllText(Path.Combine(docsDir, "content", "guide.md"), "# Guide")

        ContentProvider.copyStaticFiles docsDir outputDir

        Assert.True(File.Exists(Path.Combine(outputDir, "content", "img", "logo.svg")))
        Assert.False(File.Exists(Path.Combine(outputDir, "content", "guide.md")))

    [<Fact>]
    let ``parseFrontMatter extracts yaml and body`` () =
        let content = "---\ntitle: Hello\nweight: 10\n---\nBody here"
        match ContentProvider.parseFrontMatter content with
        | Some (meta, body) ->
            Assert.Equal("Hello", meta.Title)
            Assert.Equal("Body here", body.Trim())
        | None -> Assert.Fail("Should have parsed frontmatter")

    [<Fact>]
    let ``resolveSnippets handles transclusion and xrefs`` () =
        let package : PackageModel = { 
            Organization = ApiOrganizationModel.empty
            Version = "1.0"
            Entities = [ { Id = "M1"; Name = "add"; Kind = EntityKind.Module; Summary = []; Members = [ { Id = "M1.add"; Name = "add"; Signature = "int -> int"; Parameters = []; ReturnType = "int"; Summary = []; Remarks = []; Examples = [ { Name = "E1"; Content = "1+1"; ExpectedOutput = None; Scenario = None; IsSnapshotTest = false; NoCheckReason = None } ]; Location = { File = ""; Line = 0 } } ]; Examples = []; Entities = [] } ]
            Scenarios = []; Packages = []
        }
        let body = "Look at {{< example id=\"E1\" >}} and xref:M:M1.add"
        let resolved = ContentProvider.resolveSnippets body "." package "/"
        Assert.Contains("```fsharp origin=xml-example\n1+1\n```", resolved)
        Assert.Contains("[add](/api/M1.html#M1.add)", resolved)

    [<Fact>]
    let ``inline code links unambiguous API symbols from the Markdown tree`` () =
        let root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))
        Directory.CreateDirectory(root) |> ignore
        let file = Path.Combine(root, "guide.md")
        File.WriteAllText(file, "Use `Math.add` and `Math`. Keep `missing` as code.")
        let package : PackageModel =
            {
                Organization = ApiOrganizationModel.empty
                Version = "1.0"
                Entities =
                    [
                        {
                            Id = "Example.Math"
                            Name = "Math"
                            Kind = EntityKind.Module
                            Summary = []
                            Members = [ { Id = "Example.Math.add"; Name = "add"; Signature = "int -> int"; Parameters = []; ReturnType = "int"; Summary = []; Remarks = []; Examples = []; Location = { File = ""; Line = 0 } } ]
                            Examples = []
                            Entities = []
                        }
                    ]
                Scenarios = []
                Packages = []
            }

        let page = ContentProvider.loadPage file root package "/" "guide.html" (set [ "guide.html"; "api/Example.Math.html" ])

        Assert.Contains("<a href=\"/api/Example.Math.html#Example.Math.add\"><code>Math.add</code></a>", page.ContentHtml)
        Assert.Contains("<a href=\"/api/Example.Math.html\"><code>Math</code></a>", page.ContentHtml)
        Assert.Contains("<code>missing</code>", page.ContentHtml)

    [<Fact>]
    let ``rendered container frames sample output with a livedocs class`` () =
        let root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))
        Directory.CreateDirectory(root) |> ignore
        let file = Path.Combine(root, "guide.md")
        File.WriteAllText(file, "Intro.\n\n::: rendered\n### Demo heading\n\nSample body.\n:::\n")

        let page = ContentProvider.loadPage file root emptyPackage "/" "guide.html" (set [ "guide.html" ])

        Assert.Contains("livedocs-rendered", page.ContentHtml)
        Assert.Contains("Demo heading", page.ContentHtml)

    [<Fact>]
    let ``rendered container keeps its heading out of the page navigation`` () =
        let root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))
        Directory.CreateDirectory(root) |> ignore
        let file = Path.Combine(root, "guide.md")
        File.WriteAllText(file, "## Real heading\n\n::: rendered\n## Demo heading\n:::\n")

        let page = ContentProvider.loadPage file root emptyPackage "/" "guide.html" (set [ "guide.html" ])

        // Both headings render, but the renderer's on-this-page script filters those inside
        // `.livedocs-rendered`; the demo heading sits within that wrapper.
        let renderedIndex = page.ContentHtml.IndexOf("livedocs-rendered", StringComparison.Ordinal)
        let demoIndex = page.ContentHtml.IndexOf("Demo heading", StringComparison.Ordinal)
        Assert.True(renderedIndex >= 0 && demoIndex > renderedIndex)

    [<Fact>]
    let ``explicit xref links keep authored labels and fail when unresolved`` () =
        let root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))
        Directory.CreateDirectory(root) |> ignore
        let file = Path.Combine(root, "guide.md")
        let package : PackageModel =
            {
                Organization = ApiOrganizationModel.empty
                Version = "1.0"
                Entities = [ { Id = "Example.Math"; Name = "Math"; Kind = EntityKind.Module; Summary = []; Members = []; Examples = []; Entities = [] } ]
                Scenarios = []
                Packages = []
            }
        File.WriteAllText(file, "See [`the math module`](xref:T:Example.Math).")

        let page = ContentProvider.loadPage file root package "/" "guide.html" (set [ "guide.html"; "api/Example.Math.html" ])
        Assert.Contains("<a href=\"/api/Example.Math.html\"><code>the math module</code></a>", page.ContentHtml)

        File.WriteAllText(file, "See [`missing`](xref:T:Example.Missing).")
        let error = Assert.Throws<InvalidOperationException>(fun () -> ContentProvider.loadPage file root package "/" "guide.html" (set [ "guide.html" ]) |> ignore)
        Assert.Contains("Cross-reference 'xref:T:Example.Missing' was not found", error.Message)

    [<Fact>]
    let ``semantic code placeholders do not swallow Markdown following a fence`` () =
        let root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))
        Directory.CreateDirectory(root) |> ignore
        let file = Path.Combine(root, "guide.md")
        File.WriteAllText(file, "```fsharp no-check reason=\"Illustrative\"\nlet answer = 42\n```\n\nSee [`the math module`](xref:T:Example.Math).")
        let package : PackageModel =
            {
                Organization = ApiOrganizationModel.empty
                Version = "1.0"
                Entities = [ { Id = "Example.Math"; Name = "Math"; Kind = EntityKind.Module; Summary = []; Members = []; Examples = []; Entities = [] } ]
                Scenarios = []
                Packages = []
            }
        let semantic = { SemanticCode.defaults with Artifact = Some { SchemaVersion = History.SemanticSchemaVersion; Prelude = ""; Pages = [] } }

        let page =
            ContentProvider.scanDocsWithOptions root root package "/" semantic
            |> List.exactlyOne

        Assert.Contains("<a href=\"/api/Example.Math.html\"><code>the math module</code></a>", page.ContentHtml)
        Assert.DoesNotContain("xref:T:Example.Math", page.ContentHtml)

module DocTestRunnerTests =

    [<Fact>]
    let ``project resolver selects the project artifact rather than a copied dependency`` () =
        let root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))
        let projectDir = Path.Combine(root, "src", "Example.Project")
        let ownOutput = Path.Combine(root, "artifacts", "bin", "Example.Project", "debug")
        let copiedOutput = Path.Combine(root, "artifacts", "bin", "Unrelated.Tests", "debug")
        Directory.CreateDirectory(projectDir) |> ignore
        Directory.CreateDirectory(ownOutput) |> ignore
        Directory.CreateDirectory(copiedOutput) |> ignore
        let projectPath = Path.Combine(projectDir, "Example.Project.fsproj")
        File.WriteAllText(projectPath, "<Project><PropertyGroup><AssemblyName>Actual.Name</AssemblyName></PropertyGroup></Project>")
        for directory in [ ownOutput; copiedOutput ] do
            File.WriteAllText(Path.Combine(directory, "Actual.Name.dll"), "fixture")
            File.WriteAllText(Path.Combine(directory, "Actual.Name.xml"), "<doc />")

        let resolved = ProjectResolver.resolveAssemblyPath projectPath

        Assert.Equal(Path.Combine(ownOutput, "Actual.Name.dll"), resolved)

    [<Fact>]
    let ``project resolver picks the most recently written assembly when multiple candidates match`` () =
        let root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))
        let projectDir = Path.Combine(root, "outer", "src", "Example.Project")
        // Two ancestor levels each produce a matching `<ancestor>/artifacts/bin/Example.Project` candidate.
        let olderOutput = Path.Combine(root, "outer", "artifacts", "bin", "Example.Project")
        let newerOutput = Path.Combine(root, "artifacts", "bin", "Example.Project")
        Directory.CreateDirectory(projectDir) |> ignore
        Directory.CreateDirectory(olderOutput) |> ignore
        Directory.CreateDirectory(newerOutput) |> ignore
        let projectPath = Path.Combine(projectDir, "Example.Project.fsproj")
        File.WriteAllText(projectPath, "<Project><PropertyGroup><AssemblyName>Actual.Name</AssemblyName></PropertyGroup></Project>")
        for directory in [ olderOutput; newerOutput ] do
            File.WriteAllText(Path.Combine(directory, "Actual.Name.dll"), "fixture")
            File.WriteAllText(Path.Combine(directory, "Actual.Name.xml"), "<doc />")
        File.SetLastWriteTimeUtc(Path.Combine(olderOutput, "Actual.Name.dll"), DateTime.UtcNow.AddDays(-1.0))
        File.SetLastWriteTimeUtc(Path.Combine(newerOutput, "Actual.Name.dll"), DateTime.UtcNow)

        let resolved = ProjectResolver.resolveAssemblyPath projectPath

        Assert.Equal(Path.Combine(newerOutput, "Actual.Name.dll"), resolved)

    [<Fact>]
    let ``project resolver returns an empty assembly path when no artifacts directory exists`` () =
        let root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))
        let projectDir = Path.Combine(root, "src", "Example.Project")
        Directory.CreateDirectory(projectDir) |> ignore
        let projectPath = Path.Combine(projectDir, "Example.Project.fsproj")
        File.WriteAllText(projectPath, "<Project><PropertyGroup><AssemblyName>Actual.Name</AssemblyName></PropertyGroup></Project>")

        let resolved = ProjectResolver.resolveAssemblyPath projectPath

        Assert.Equal("", resolved)

    [<Fact>]
    let ``ExampleTranscript parses FSI sessions`` () =
        let parsed =
            ExampleTranscript.parse
                """
                > let x = 1;;
                > x;;
                val x: int = 1
                val it: int = 1
                """

        Assert.Contains("let x = 1;;", parsed.Script)
        Assert.Contains("x;;", parsed.Script)
        Assert.Equal(Some "val x: int = 1\nval it: int = 1", parsed.ExpectedOutput)

    [<Fact>]
    let ``ExampleTranscript preserves multiline FSI input`` () =
        let parsed =
            ExampleTranscript.parse
                """
                > ExampleModel.Create("Basic Usage", "1+1", Some "2", None);;
                val it: ExampleModel = { Name = "Basic Usage"; Content = "1+1"; ExpectedOutput = Some "2"; Scenario = None; IsSnapshotTest = false; NoCheckReason = None }
                """

        Assert.Contains("ExampleModel.Create(\"Basic Usage\"", parsed.Script)
        Assert.Equal(Some "val it: ExampleModel = { Name = \"Basic Usage\"; Content = \"1+1\"; ExpectedOutput = Some \"2\"; Scenario = None; IsSnapshotTest = false; NoCheckReason = None }", parsed.ExpectedOutput)

    [<Fact>]
    let ``a transcript example runs and matches its documented output`` () =
        let package : PackageModel =
            {
                Organization = ApiOrganizationModel.empty
                Version = "1.0"
                Entities =
                    [
                        {
                            Id = "Test.Module"
                            Name = "Module"
                            Kind = EntityKind.Module
                            Summary = []
                            Members = []
                            Examples =
                                [
                                    {
                                        Name = "SessionExample"
                                        Content =
                                            """
                                            > let x = 1;;
                                            > x + 2;;
                                            val x: int = 1
                                            val it: int = 3
                                            """
                                        ExpectedOutput = Some "val x: int = 1\nval it: int = 3"
                                        Scenario = None
                                        IsSnapshotTest = true; NoCheckReason = None
                                    }
                                ]
                            Entities = []
                        }
                    ]
                Scenarios = []; Packages = []
            }

        let projectPath = Path.GetFullPath("src/FsLiveDocs.Core/FsLiveDocs.Core.fsproj")
        let snapshot = DocTestRunner.collectSnapshotByName package projectPath [] "SessionExample" |> Async.RunSynchronously
        Assert.Equal(ExampleStatus.Verified, snapshot.Status)

    [<Fact>]
    let ``collectSnapshots returns structured snapshot payload`` () =
        let package : PackageModel =
            {
                Organization = ApiOrganizationModel.empty
                Version = "1.0"
                Entities =
                    [
                        {
                            Id = "Test.Module"
                            Name = "Module"
                            Kind = EntityKind.Module
                            Summary = []
                            Members = []
                            Examples =
                                [
                                    {
                                        Name = "SnapshotExample"
                                        Content =
                                            """
                                            > let x = 1;;
                                            > x + 2;;
                                            val x: int = 1
                                            val it: int = 3
                                            """
                                        ExpectedOutput = Some "val x: int = 1\nval it: int = 3"
                                        Scenario = None
                                        IsSnapshotTest = true; NoCheckReason = None
                                    }
                                    {
                                        Name = "SecondSnapshotExample"
                                        Content =
                                            """
                                            > let x = 10;;
                                            > x + 5;;
                                            val x: int = 10
                                            val it: int = 15
                                            """
                                        ExpectedOutput = Some "val x: int = 10\nval it: int = 15"
                                        Scenario = None
                                        IsSnapshotTest = true; NoCheckReason = None
                                    }
                                ]
                            Entities = []
                        }
                    ]
                Scenarios = []; Packages = []
            }

        let projectPath = Path.GetFullPath("src/FsLiveDocs.Core/FsLiveDocs.Core.fsproj")
        let snapshot = DocTestRunner.collectSnapshots package projectPath [] |> Async.RunSynchronously
        Assert.Equal(2, snapshot.Examples.Length)
        Assert.All(snapshot.Examples, fun example -> Assert.Equal(ExampleStatus.Verified, example.Status))
        Assert.Equal(Some "val x: int = 1\nval it: int = 3", snapshot.Examples.Head.ExpectedOutput)

module ViewTests =

    let private defaultSiteConfig = SiteConfig.empty

    [<Fact>]
    let ``tooltip surface is explicitly opaque`` () =
        let package : PackageModel = { Version = "1.0"; Entities = []; Scenarios = []; Packages = [] ; Organization = ApiOrganizationModel.empty }
        let page = { Metadata = ContentMetadata.empty "Guide"; ContentHtml = ""; Markdown = ""; FilePath = "guide.md"; OutputPath = "guide.html"; SectionOrder = 0 }
        let context : SiteBuilder.SiteRenderContext =
            { AllPages = [ page ]; Package = package; Config = defaultSiteConfig; Versions = []; Theme = "dark"; RootPath = ""; SiteRootPath = "" }

        let html = SiteBuilder.renderPage page context

        Assert.Contains("background: #0f172a !important", html)
        Assert.Contains("background-image: linear-gradient(#0f172a, #0f172a) !important", html)

    [<Fact>]
    let ``wide Markdown tables scroll inside the content column`` () =
        let package : PackageModel = { Version = "1.0"; Entities = []; Scenarios = []; Packages = [] ; Organization = ApiOrganizationModel.empty }
        let page = { Metadata = ContentMetadata.empty "Guide"; ContentHtml = ""; Markdown = ""; FilePath = "guide.md"; OutputPath = "guide.html"; SectionOrder = 0 }
        let context : SiteBuilder.SiteRenderContext =
            { AllPages = [ page ]; Package = package; Config = defaultSiteConfig; Versions = []; Theme = "dark"; RootPath = ""; SiteRootPath = "" }

        let html = SiteBuilder.renderPage page context

        Assert.Contains(".prose table:not(.pre) { display: block; max-width: 100%; overflow-x: auto; }", html)

    [<Fact>]
    let ``sidebar orders a folder by its earliest prefixed page`` () =
        let metadata title = ContentMetadata.empty title
        let page source output title = { Metadata = metadata title; ContentHtml = ""; Markdown = ""; FilePath = source; OutputPath = output; SectionOrder = 0 }
        let pages =
            [ page "01-start.md" "start.html" "Get started"
              page "02-guides/01-examples.md" "guides/examples.html" "Examples"
              page "03-advanced.md" "advanced.html" "Advanced" ]
        let package : PackageModel = { Version = "1.0"; Entities = []; Scenarios = []; Packages = [] ; Organization = ApiOrganizationModel.empty }
        let context : SiteBuilder.SiteRenderContext =
            { AllPages = pages; Package = package; Config = defaultSiteConfig; Versions = []; Theme = "light"; RootPath = ""; SiteRootPath = "" }

        let html = SiteBuilder.renderPage pages.Head context

        let startIndex = html.LastIndexOf("href=\"start.html\"")
        let guidesIndex = html.LastIndexOf("href=\"guides/examples.html\"")
        let advancedIndex = html.LastIndexOf("href=\"advanced.html\"")
        Assert.True(startIndex >= 0 && startIndex < guidesIndex, $"start={startIndex}, guides={guidesIndex}, advanced={advancedIndex}")
        Assert.True(guidesIndex < advancedIndex, $"start={startIndex}, guides={guidesIndex}, advanced={advancedIndex}")

    [<Fact>]
    let ``sourceLinkHref builds github source links`` () =
        let config = { defaultSiteConfig with RepoUrl = Some "https://github.com/user/repo" }
        let link = View.sourceLinkHref config { File = "src/Example.fs"; Line = 42 }
        Assert.Equal(Some "https://github.com/user/repo/blob/main/src/Example.fs#L42", link)

    [<Fact>]
    let ``sourceLinkHref uses the configured host pattern and branch`` () =
        let config =
            { defaultSiteConfig with
                SourceUrlPattern = Some "https://gitlab.com/org/repo/-/blob/{branch}/{path}#L{line}"
                SourceBranch = Some "release/0.11" }
        let link = View.sourceLinkHref config { File = "src/Example.fs"; Line = 42 }
        Assert.Equal(Some "https://gitlab.com/org/repo/-/blob/release%2F0.11/src/Example.fs#L42", link)

    [<Fact>]
    let ``renderEntityPage renders record pages with a field table`` () =
        let recordEntity : EntityModel =
            {
                Id = "FsLiveDocs.Core.ParameterModel"
                Name = "ParameterModel"
                Kind = EntityKind.Record
                Summary = [ Documentation.text "Represents a parameter of a function or method." ]
                Members =
                    [
                        {
                            Id = "FsLiveDocs.Core.ParameterModel.Name"
                            Name = "Name"
                            Signature = "string"
                            Parameters = []
                            ReturnType = "string"
                            Summary = [ Documentation.text "The name of the parameter." ]
                            Remarks = []
                            Examples = []
                            Location = { File = ""; Line = 0 }
                        }
                    ]
                Examples = []
                Entities = []
            }

        let package : PackageModel = { Version = "1.0"; Entities = [ recordEntity ]; Scenarios = []; Packages = [ { Name = "FsLiveDocs.Core"; EntityIds = [ recordEntity.Id ]; Description = None } ] ; Organization = ApiOrganizationModel.empty }
        let context : SiteBuilder.SiteRenderContext =
            {
                AllPages = []
                Package = package
                Config = defaultSiteConfig
                Versions = []
                Theme = "light"
                RootPath = "../"
                SiteRootPath = "../"
            }
        let html = SiteBuilder.renderEntityPage recordEntity context

        Assert.Contains("Fields", html)
        Assert.Contains("Represents a parameter of a function or method.", html)
        Assert.Contains("FsLiveDocs.Core", html)
        Assert.DoesNotContain("Specification", html)

module SiteBuilderTests =

    let private defaultSiteConfig = SiteConfig.empty

    [<Fact>]
    let ``history renders persisted semantic hovers without a historical project`` () =
        let root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))
        let docsDir = Path.Combine(root, "tagged", "docs")
        let outputDir = Path.Combine(root, "output")
        Directory.CreateDirectory(docsDir) |> ignore
        let markdown = "---\ntitle: Historical\n---\n```fsharp\nlet answer = 42\n```"
        File.WriteAllText(Path.Combine(docsDir, "index.md"), markdown)
        let discovered = DocumentationDiscovery.discoverMarkdown "index.md" None markdown |> List.head
        let semanticBlock = {
            Id = discovered.Id; SourceHash = discovered.SourceHash; ContextHash = DocumentationDiscovery.contextHash "" [ discovered ]
            Lines = [ { Tokens = [ { Text = "let"; Kind = Keyword; Tooltip = None }; { Text = " answer = 42"; Kind = Identifier; Tooltip = Some 0 } ] } ]
            Tooltips = [ { Signature = Some "answer: int"; Documentation = Some "Stored release documentation."; Sections = []; Footer = None; Link = None } ]
            Diagnostics = []; ExampleContext = None
        }
        let artifact = { SchemaVersion = History.SemanticSchemaVersion; Prelude = ""; Pages = [ { SourcePath = "index.md"; Blocks = [ semanticBlock ] } ] }
        let options = { SemanticCode.defaults with Artifact = Some artifact }
        let package : PackageModel = { Version = "1.0.0"; Entities = []; Scenarios = []; Packages = [] ; Organization = ApiOrganizationModel.empty }
        let pages = ContentProvider.scanDocsWithOptions docsDir (Path.GetDirectoryName docsDir) package "" options

        SiteBuilder.buildHistory "1.0.0" [ "1.0.0", package, pages, docsDir ] defaultSiteConfig "light" outputDir

        let html = File.ReadAllText(Path.Combine(outputDir, "index.html"))
        Assert.Contains("answer: int", html)
        Assert.Contains("Stored release documentation.", html)
        Assert.Contains("data-fsdocs-tip", html)

    [<Fact>]
    let ``historical version pages keep sidebar and same-version links inside their own history subtree`` () =
        let root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))
        let outputDir = Path.Combine(root, "output")

        let makeSite version =
            let docsDir = Path.Combine(root, version, "docs")
            Directory.CreateDirectory(docsDir) |> ignore
            File.WriteAllText(Path.Combine(docsDir, "index.md"), "---\ntitle: Home\n---\nHello")
            File.WriteAllText(Path.Combine(docsDir, "guide.md"), "---\ntitle: Guide\n---\nGuide body")
            let package : PackageModel = { Version = version; Entities = []; Scenarios = []; Packages = [] ; Organization = ApiOrganizationModel.empty }
            let pages = ContentProvider.scanDocsWithOptions docsDir docsDir package "" SemanticCode.defaults
            version, package, pages, docsDir

        let v2 = makeSite "2.0.0"
        let v1 = makeSite "1.0.0"

        SiteBuilder.buildHistory "2.0.0" [ v2; v1 ] defaultSiteConfig "light" outputDir

        let v1Guide = File.ReadAllText(Path.Combine(outputDir, "history", "1.0.0", "guide.html"))

        // Sidebar's Home link must stay inside history/1.0.0/, not climb back to the
        // current version's index.html at the site root.
        Assert.Contains("href=\"index.html\"", v1Guide)
        Assert.DoesNotContain("href=\"../../index.html\"", v1Guide)

        // The version switcher must always be resolvable from the true site root
        // (it needs to reach the sibling "history/{version}/" tree), and must
        // preserve the current page rather than always targeting index.html.
        Assert.Contains("href=\"../../guide.html\"", v1Guide)
        Assert.Contains("href=\"../../history/1.0.0/guide.html\"", v1Guide)
        Assert.DoesNotContain("href=\"../../history/1.0.0/index.html\"", v1Guide)

    [<Fact>]
    let ``API summaries link compiler references to generated entity pages`` () =
        let exitEntity = {
            Id = "Example.Exit`2"
            Name = "Exit<'value, 'error>"
            Kind = EntityKind.Union
            Summary = []
            Members = []
            Examples = []
            Entities = []
        }
        let deferredEntity = {
            Id = "Example.Deferred`2"
            Name = "Deferred<'error, 'value>"
            Kind = EntityKind.Union
            Summary =
                [ Documentation.text "A handoff containing "
                  {
                      Kind = DocumentationNodeKind.SymbolReference
                      Text = None
                      Target = Some "T:Example.Exit`2"
                      Language = None
                      Children = [ Documentation.text "Exit" ]
                  }
                  Documentation.text "." ]
            Members = []
            Examples = []
            Entities = []
        }
        let package : PackageModel = { Version = "1.0"; Entities = [ exitEntity; deferredEntity ]; Scenarios = []; Packages = [] ; Organization = ApiOrganizationModel.empty }
        let context : SiteBuilder.SiteRenderContext = {
            AllPages = []
            Package = package
            Config = defaultSiteConfig
            Versions = []
            Theme = "light"
            RootPath = "../"
            SiteRootPath = "../"
        }

        let html = SiteBuilder.renderEntityPage deferredEntity context

        Assert.Contains("href=\"Example.Exit`2.html\"", html)
        Assert.DoesNotContain("/reference/", html)

    [<Fact>]
    let ``renderer leaves unresolved symbol references unlinked`` () =
        let outputDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))
        let entity = {
            Id = "Example.Broken"
            Name = "Broken"
            Kind = EntityKind.Type
            Summary =
                [ Documentation.text "See "
                  {
                      Kind = DocumentationNodeKind.SymbolReference
                      Text = None
                      Target = Some "T:Example.Missing"
                      Language = None
                      Children = [ Documentation.text "Missing" ]
                  }
                  Documentation.text "." ]
            Members = []
            Examples = []
            Entities = []
        }
        let package : PackageModel = { Version = "1.0"; Entities = [ entity ]; Scenarios = []; Packages = [] ; Organization = ApiOrganizationModel.empty }

        SiteBuilder.build {
            Pages = []
            Package = package
            Config = defaultSiteConfig
            Versions = []
            Theme = "light"
            RootPath = ""
            SiteRootPath = ""
            OutputDir = outputDir
        }

        let html = File.ReadAllText(Path.Combine(outputDir, "api", "Example.Broken.html"))
        Assert.Contains("See Missing.", html)
        Assert.DoesNotContain("Example.Missing.html", html)

    [<Fact>]
    let ``generateLlmsTxt includes the expected heading`` () =
        let package : PackageModel = { Version = "1.0"; Entities = []; Scenarios = []; Packages = [] ; Organization = ApiOrganizationModel.empty }
        let summary = SiteBuilder.generateLlmsTxt package

        Assert.StartsWith("# API Reference for LLMs", summary)

    [<Fact>]
    let ``build preserves an authored homepage and nested page paths`` () =
        let outputDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))
        let metadata title = ContentMetadata.empty title
        let pages =
            [
                { Metadata = metadata "Home"; ContentHtml = "<h1>Consumer home</h1>"; Markdown = ""; FilePath = "docs/index.md"; OutputPath = "index.html"; SectionOrder = Int32.MaxValue }
                { Metadata = metadata "Client"; ContentHtml = "<h1>Client</h1>"; Markdown = ""; FilePath = "docs/01-http/02-client.md"; OutputPath = "http/client.html"; SectionOrder = 1 }
                { Metadata = metadata "Advanced"; ContentHtml = "<h1>Advanced</h1>"; Markdown = ""; FilePath = "docs/01-http/01-advanced/_index.md"; OutputPath = "http/advanced/index.html"; SectionOrder = 1 }
                { Metadata = metadata "Retries"; ContentHtml = "<h1>Retries</h1>"; Markdown = ""; FilePath = "docs/01-http/01-advanced/01-retries.md"; OutputPath = "http/advanced/retries.html"; SectionOrder = 1 }
            ]
        let package : PackageModel = { Version = "1.0"; Entities = []; Scenarios = []; Packages = [] ; Organization = ApiOrganizationModel.empty }

        SiteBuilder.build {
            Pages = pages
            Package = package
            Config = defaultSiteConfig
            Versions = []
            Theme = "light"
            RootPath = ""
            SiteRootPath = ""
            OutputDir = outputDir
        }

        let homepage = File.ReadAllText(Path.Combine(outputDir, "index.html"))
        let nestedPage = File.ReadAllText(Path.Combine(outputDir, "http", "client.html"))
        Assert.Contains("Consumer home", homepage)
        Assert.False(Directory.Exists(Path.Combine(outputDir, "blog")), "A site without dated posts should not get blog output.")
        Assert.DoesNotContain("Verified documentation for the F# ecosystem", homepage)
        Assert.Contains("href=\"../index.html\"", nestedPage)
        Assert.DoesNotContain("class=\"group\" open=", nestedPage)
        Assert.Contains("data-docs-group=\"http/advanced\"", nestedPage)
        Assert.True(nestedPage.IndexOf("data-docs-group=\"http/advanced\"", StringComparison.Ordinal) < nestedPage.IndexOf(">Client</a>", StringComparison.Ordinal))
        Assert.Contains("currentSidebarLink.setAttribute('aria-current', 'page')", nestedPage)
        Assert.Contains("const isManagedFSharp = code.closest('.livedocs-code') !== null", nestedPage)
        Assert.Contains("if (!isManagedFSharp)", nestedPage)
        Assert.DoesNotContain("code-copy-button", nestedPage)
        Assert.Contains("navigator.clipboard", nestedPage)
        Assert.Contains("--livedocs-code-background: #f6f8fa;", nestedPage)
        Assert.Contains("html[data-theme=\"dark\"] pre.code-frame", nestedPage)
        Assert.Contains("--livedocs-code-background: #161b22;", nestedPage)
        Assert.Contains(".livedocs-code { position: relative; margin: 1.7142857em -1.5rem; }", nestedPage)
        Assert.Contains("window.Prism.manual = true", nestedPage)
        Assert.True(nestedPage.IndexOf("window.Prism.manual = true", StringComparison.Ordinal) < nestedPage.IndexOf("prism.min.js", StringComparison.Ordinal))
        Assert.Contains(".livedocs-code .tok-keyword { color: var(--livedocs-code-keyword); }", nestedPage)
        Assert.Contains("#sidebar-root [data-sidebar-item=\"true\"] a[href]", nestedPage)
        Assert.Contains("<div id=\"search-ui\" class=\"hidden md:block not-prose\"></div>", nestedPage)
        Assert.Contains("#search-ui .pagefind-ui__drawer", nestedPage)
        Assert.Contains("overflow-wrap: anywhere", nestedPage)
        Assert.DoesNotContain("not-prose mb-12", nestedPage)
        Assert.Contains("el.style.display = el.getAttribute('data-theme-variant') === theme ? 'block' : 'none'", nestedPage)

    [<Fact>]
    let ``build renders consumer identity and navigation`` () =
        let outputDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))
        let package : PackageModel = { Version = "1.0"; Entities = []; Scenarios = []; Packages = [] ; Organization = ApiOrganizationModel.empty }
        let config = {
            RepoUrl = Some "https://github.com/example/library"
            SourceUrlPattern = None
            SourceBranch = None
            SiteName = Some "Example Library"
            LogoText = Some "EL"
            LogoPath = Some "content/example-logo.svg"
            LogoDarkPath = Some "content/example-logo-dark.svg"
            LogoThemes = None
            ShowSiteName = None
            Stylesheet = Some "content/example.css"
            HeadHtml = None
            Themes = Some [ "light"; "dark" ]
            Navigation = Some [ { Label = "Guides"; Href = "index.html" }; { Label = "Source"; Href = "https://github.com/example/library" } ]
            FSharpPrelude = None
            CommentsProvider = None
            ExampleContext = None
            ExampleStatusBadges = None
            BlogFeedFullContent = None
        }

        SiteBuilder.build {
            Pages = []
            Package = package
            Config = config
            Versions = []
            Theme = "light"
            RootPath = ""
            SiteRootPath = ""
            OutputDir = outputDir
        }

        let homepage = File.ReadAllText(Path.Combine(outputDir, "index.html"))
        Assert.Contains("Home - Example Library", homepage)
        Assert.Contains("src=\"content/example-logo.svg\"", homepage)
        Assert.Contains("src=\"content/example-logo-dark.svg\"", homepage)
        Assert.Contains("data-theme-variant=\"light\"", homepage)
        Assert.Contains("data-theme-variant=\"dark\"", homepage)
        Assert.Contains("applySiteTheme", homepage)
        Assert.Contains("alt=\"Example Library\"", homepage)
        Assert.Contains(">Example Library<", homepage)
        Assert.Contains("href=\"content/example.css\"", homepage)
        Assert.DoesNotContain("data-set-theme=\"cupcake\"", homepage)
        Assert.Contains("href=\"https://github.com/example/library\"", homepage)

    [<Fact>]
    let ``site writes annotated Markdown mirrors and llms full output`` () =
        let outputDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))
        let package: PackageModel = { Version = "1.0"; Entities = []; Scenarios = []; Packages = []; Organization = ApiOrganizationModel.empty }
        let annotated = "```fsharp\n// Page setup (hidden on the site; needed to run the examples below)\nopen System\n```\n// [verified by docs build]\n```fsharp\nlet value = 42\n```\n```fsharp\n// val value: int\n```"
        let page: ContentPage = {
            Metadata = ContentMetadata.empty "Guide"
            ContentHtml = "<p>Requires &amp; types: val value: int</p>"
            Markdown = annotated
            FilePath = "guide.md"
            OutputPath = "guide.html"
            SectionOrder = 0 }
        SiteBuilder.build {
            Pages = [ page ]; Package = package; Config = SiteConfig.empty; Versions = []
            Theme = "light"; RootPath = ""; SiteRootPath = ""; OutputDir = outputDir }
        Assert.Contains("// val value: int", File.ReadAllText(Path.Combine(outputDir, "guide.md")))
        let mirror = File.ReadAllText(Path.Combine(outputDir, "guide.md"))
        let llms = File.ReadAllText(Path.Combine(outputDir, "llms-full.txt"))
        Assert.Contains("// val value: int", llms)
        for text in [ mirror; llms ] do
            Assert.Contains("// [verified by docs build]", text)
            Assert.Contains("// Page setup (hidden on the site; needed to run the examples below)", text)
        Assert.Contains("llms-full.txt", File.ReadAllText(Path.Combine(outputDir, "llms.txt")))
        Assert.Contains("Requires &amp; types", File.ReadAllText(Path.Combine(outputDir, "guide.html")))

    [<Fact>]
    let ``api index includes nested entities`` () =
        let outputDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))
        let child = {
            Id = "Example.Widget"
            Name = "Widget"
            Kind = EntityKind.Record
            Summary = [ Documentation.text "A useful widget." ]
            Members = []
            Examples = []
            Entities = []
        }
        let root = {
            Id = "Example"
            Name = "Example"
            Kind = EntityKind.Namespace
            Summary = [ Documentation.text "Example APIs." ]
            Members = []
            Examples = []
            Entities = [ child ]
        }
        let package : PackageModel = { Version = "1.0"; Entities = [ root ]; Scenarios = []; Packages = [] ; Organization = ApiOrganizationModel.empty }

        SiteBuilder.build {
            Pages = []
            Package = package
            Config = defaultSiteConfig
            Versions = []
            Theme = "light"
            RootPath = ""
            SiteRootPath = ""
            OutputDir = outputDir
        }

        let apiIndex = File.ReadAllText(Path.Combine(outputDir, "api.html"))
        Assert.Contains("href=\"api/Example.Widget.html\"", apiIndex)
        Assert.Contains("A useful widget.", apiIndex)

    [<Fact>]
    let ``sidebar groups API reference by configured project order`` () =
        let outputDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))
        let entity id name = {
            Id = id
            Name = name
            Kind = EntityKind.Module
            Summary = []
            Members = []
            Examples = []
            Entities = []
        }
        let first = entity "Shared.First" "First"
        let second = entity "Shared.Second" "Second"
        let shared = {
            Id = "Shared"
            Name = "Shared"
            Kind = EntityKind.Namespace
            Summary = []
            Members = []
            Examples = []
            Entities = [ first; second ]
        }
        let package : PackageModel = {
            Organization = ApiOrganizationModel.empty
            Version = "1.0"
            Entities = [ shared ]
            Scenarios = []
            Packages = [
                { Name = "Second.Project"; EntityIds = [ "Shared"; second.Id ]; Description = None }
                { Name = "First.Project"; EntityIds = [ "Shared"; first.Id ]; Description = None }
            ]
        }

        SiteBuilder.build {
            Pages = []
            Package = package
            Config = defaultSiteConfig
            Versions = []
            Theme = "light"
            RootPath = ""
            SiteRootPath = ""
            OutputDir = outputDir
        }

        let homepage = File.ReadAllText(Path.Combine(outputDir, "index.html"))
        let secondProject = homepage.IndexOf(">Second.Project<", StringComparison.Ordinal)
        let firstProject = homepage.IndexOf(">First.Project<", StringComparison.Ordinal)
        Assert.True(secondProject >= 0)
        Assert.True(firstProject > secondProject)

        let secondMenu = homepage.Substring(secondProject, firstProject - secondProject)
        Assert.Contains(">Second</a>", secondMenu)
        Assert.DoesNotContain(">First</a>", secondMenu)

    [<Fact>]
    let ``API reference index groups entities by project`` () =
        let outputDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))
        let entity id name = {
            Id = id
            Name = name
            Kind = EntityKind.Module
            Summary = []
            Members = []
            Examples = []
            Entities = []
        }
        let first = entity "Shared.First" "First"
        let second = entity "Shared.Second" "Second"
        let shared = {
            Id = "Shared"
            Name = "Shared"
            Kind = EntityKind.Namespace
            Summary = []
            Members = []
            Examples = []
            Entities = [ first; second ]
        }
        let package : PackageModel = {
            Organization = ApiOrganizationModel.empty
            Version = "1.0"
            Entities = [ shared ]
            Scenarios = []
            Packages = [
                { Name = "Second.Project"; EntityIds = [ "Shared"; second.Id ]; Description = None }
                { Name = "First.Project"; EntityIds = [ "Shared"; first.Id ]; Description = None }
            ]
        }

        SiteBuilder.build {
            Pages = []
            Package = package
            Config = defaultSiteConfig
            Versions = []
            Theme = "light"
            RootPath = ""
            SiteRootPath = ""
            OutputDir = outputDir
        }

        let apiIndex = File.ReadAllText(Path.Combine(outputDir, "api.html"))
        let secondProject = apiIndex.IndexOf(">Second.Project<", StringComparison.Ordinal)
        let firstProject = apiIndex.IndexOf(">First.Project<", StringComparison.Ordinal)
        Assert.True(secondProject >= 0)
        Assert.True(firstProject > secondProject)

        let secondSection = apiIndex.Substring(secondProject, firstProject - secondProject)
        Assert.Contains(">Second<", secondSection)
        Assert.DoesNotContain(">First<", secondSection)

    [<Fact>]
    let ``entity page hides a package badge that only restates the entity's own namespace`` () =
        let outputDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))
        let owned = {
            Id = "Axial.Layers"
            Name = "Layers"
            Kind = EntityKind.Namespace
            Summary = []
            Members = []
            Examples = []
            Entities = []
        }
        let shared = {
            Id = "Axial.Shared"
            Name = "Shared"
            Kind = EntityKind.Namespace
            Summary = []
            Members = []
            Examples = []
            Entities = []
        }
        let package : PackageModel = {
            Organization = ApiOrganizationModel.empty
            Version = "1.0"
            Entities = [ owned; shared ]
            Scenarios = []
            Packages = [
                { Name = "Axial.Layers"; EntityIds = [ owned.Id; shared.Id ]; Description = None }
                { Name = "Axial.PlatformService"; EntityIds = [ shared.Id ]; Description = None }
            ]
        }

        SiteBuilder.build {
            Pages = []
            Package = package
            Config = defaultSiteConfig
            Versions = []
            Theme = "light"
            RootPath = ""
            SiteRootPath = ""
            OutputDir = outputDir
        }

        let ownedPage = File.ReadAllText(Path.Combine(outputDir, "api", "Axial.Layers.html"))
        Assert.DoesNotContain("badge-outline font-mono", ownedPage)

        let sharedPage = File.ReadAllText(Path.Combine(outputDir, "api", "Axial.Shared.html"))
        Assert.Contains(">Axial.Layers<", sharedPage)
        Assert.Contains(">Axial.PlatformService<", sharedPage)

    [<Fact>]
    let ``sidebar package group omits ancestor namespace wrappers`` () =
        let outputDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))
        let builders = {
            Id = "Axial.Layers.Builders"
            Name = "Builders"
            Kind = EntityKind.Module
            Summary = []
            Members = []
            Examples = []
            Entities = []
        }
        let layer = {
            Id = "Axial.Layers.Layer"
            Name = "Layer"
            Kind = EntityKind.Module
            Summary = []
            Members = []
            Examples = []
            Entities = []
        }
        let axialLayers = {
            Id = "Axial.Layers"
            Name = "Layers"
            Kind = EntityKind.Namespace
            Summary = []
            Members = []
            Examples = []
            Entities = [ builders; layer ]
        }
        let axial = {
            Id = "Axial"
            Name = "Axial"
            Kind = EntityKind.Namespace
            Summary = []
            Members = []
            Examples = []
            Entities = [ axialLayers ]
        }
        let package : PackageModel = {
            Organization = ApiOrganizationModel.empty
            Version = "1.0"
            Entities = [ axial ]
            Scenarios = []
            Packages = [
                { Name = "Axial.Layers"; EntityIds = [ builders.Id; layer.Id ]; Description = None }
            ]
        }

        SiteBuilder.build {
            Pages = []
            Package = package
            Config = defaultSiteConfig
            Versions = []
            Theme = "light"
            RootPath = ""
            SiteRootPath = ""
            OutputDir = outputDir
        }

        let homepage = File.ReadAllText(Path.Combine(outputDir, "index.html"))
        let groupStart = homepage.IndexOf(">Axial.Layers<", StringComparison.Ordinal)
        Assert.True(groupStart >= 0)
        Assert.Contains("href=\"api/packages/Axial.Layers.html", homepage.Substring(max 0 (groupStart - 200), 200))

        let groupEnd = homepage.IndexOf("</details>", groupStart, StringComparison.Ordinal)
        let groupBody = homepage.Substring(groupStart, groupEnd - groupStart)
        Assert.DoesNotContain(">Axial<", groupBody)
        Assert.DoesNotContain(">Layers<", groupBody)
        Assert.Contains(">Builders<", groupBody)
        Assert.Contains(">Layer<", groupBody)

    [<Fact>]
    let ``package module with the package id does not hide sibling API entries`` () =
        let outputDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))
        let schemaModule = {
            Id = "Reified.Schema"
            Name = "Schema"
            Kind = EntityKind.Module
            Summary = []
            Members = []
            Examples = []
            Entities = []
        }
        let schemaType = {
            Id = "Reified.Schema`1"
            Name = "Schema<'model>"
            Kind = EntityKind.Type
            Summary = []
            Members = []
            Examples = []
            Entities = []
        }
        let inspectModule = {
            Id = "Reified.Inspect"
            Name = "Inspect"
            Kind = EntityKind.Module
            Summary = []
            Members = []
            Examples = []
            Entities = []
        }
        let reified = {
            Id = "Reified"
            Name = "Reified"
            Kind = EntityKind.Namespace
            Summary = []
            Members = []
            Examples = []
            Entities = [ schemaModule; schemaType; inspectModule ]
        }
        let package : PackageModel = {
            Organization = ApiOrganizationModel.empty
            Version = "1.0"
            Entities = [ reified ]
            Scenarios = []
            Packages = [
                { Name = "Reified.Schema"; EntityIds = [ schemaModule.Id; schemaType.Id; inspectModule.Id ]; Description = None }
            ]
        }

        SiteBuilder.build {
            Pages = []
            Package = package
            Config = defaultSiteConfig
            Versions = []
            Theme = "light"
            RootPath = ""
            SiteRootPath = ""
            OutputDir = outputDir
        }

        let schemaPage = File.ReadAllText(Path.Combine(outputDir, "api", "Reified.Schema.html"))
        let groupStart = schemaPage.IndexOf(">Reified.Schema<", StringComparison.Ordinal)
        let groupEnd = schemaPage.IndexOf("</details>", groupStart, StringComparison.Ordinal)
        let groupBody = schemaPage.Substring(groupStart, groupEnd - groupStart)
        Assert.DoesNotContain(">Reified<", groupBody)
        Assert.Contains("Reified.Schema`1.html", schemaPage)
        Assert.Contains("Reified.Inspect.html", schemaPage)

    let private renderPackagePage (entities: EntityModel list) (info: PackageInfo) =
        let outputDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))
        let package : PackageModel = { Version = "1.0"; Entities = entities; Scenarios = []; Packages = [ info ] ; Organization = ApiOrganizationModel.empty }

        SiteBuilder.build {
            Pages = []
            Package = package
            Config = defaultSiteConfig
            Versions = []
            Theme = "light"
            RootPath = ""
            SiteRootPath = ""
            OutputDir = outputDir
        }

        File.ReadAllText(Path.Combine(outputDir, "api", "packages", info.Name + ".html"))

    let private summarized id name summary : EntityModel =
        { Id = id
          Name = name
          Kind = EntityKind.Module
          Summary = (if summary = "" then [] else [ Documentation.text summary ])
          Members = []
          Examples = []
          Entities = [] }

    [<Fact>]
    let ``package page introduces the package with its description, not the first entity's summary`` () =
        let catalogue = summarized "Pkg.Catalogue" "Catalogue" "The built-in message catalogue."
        let other = summarized "Pkg.Other" "Other" ""
        let page =
            renderPackagePage
                [ catalogue; other ]
                { Name = "Pkg"; EntityIds = [ catalogue.Id; other.Id ]; Description = Some "Reusable <value> constraints." }

        Assert.Contains("Reusable &lt;value&gt; constraints.", page)
        Assert.DoesNotContain("built-in message catalogue", page)

    [<Fact>]
    let ``package page prefers an entity named like the package over the description`` () =
        let root = summarized "Pkg" "Pkg" "Root module summary."
        let page =
            renderPackagePage [ root ] { Name = "Pkg"; EntityIds = [ root.Id ]; Description = Some "Project description." }

        Assert.Contains("Root module summary.", page)
        Assert.DoesNotContain("Project description.", page)

    [<Fact>]
    let ``package page has no introduction without a description or a same-named entity`` () =
        let catalogue = summarized "Pkg.Catalogue" "Catalogue" "The built-in message catalogue."
        let page =
            renderPackagePage [ catalogue ] { Name = "Pkg"; EntityIds = [ catalogue.Id ]; Description = None }

        Assert.DoesNotContain("built-in message catalogue", page)

    [<Fact>]
    let ``entity page Contents omits another project's own root namespace`` () =
        let outputDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))
        let app = {
            Id = "Axial.App"
            Name = "App"
            Kind = EntityKind.Module
            Summary = []
            Members = []
            Examples = []
            Entities = []
        }
        let axialLayers = {
            Id = "Axial.Layers"
            Name = "Layers"
            Kind = EntityKind.Namespace
            Summary = []
            Members = []
            Examples = []
            Entities = []
        }
        let axial = {
            Id = "Axial"
            Name = "Axial"
            Kind = EntityKind.Namespace
            Summary = []
            Members = []
            Examples = []
            Entities = [ app; axialLayers ]
        }
        let package : PackageModel = {
            Organization = ApiOrganizationModel.empty
            Version = "1.0"
            Entities = [ axial ]
            Scenarios = []
            Packages = [
                { Name = "Axial"; EntityIds = [ app.Id ]; Description = None }
                { Name = "Axial.Layers"; EntityIds = []; Description = None }
            ]
        }

        SiteBuilder.build {
            Pages = []
            Package = package
            Config = defaultSiteConfig
            Versions = []
            Theme = "light"
            RootPath = ""
            SiteRootPath = ""
            OutputDir = outputDir
        }

        let axialPage = File.ReadAllText(Path.Combine(outputDir, "api", "Axial.html"))
        Assert.Contains(">App<", axialPage)
        Assert.DoesNotContain(">Layers<", axialPage)

    [<Fact>]
    let ``package sidebar link opens a distinct package landing page`` () =
        let outputDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))
        let attribute = {
            Id = "Axial.Telemetry.Attribute"
            Name = "Attribute"
            Kind = EntityKind.Type
            Summary = []
            Members = []
            Examples = []
            Entities = []
        }
        let fiberTelemetry = {
            Id = "Axial.Telemetry.FiberTelemetry"
            Name = "FiberTelemetry"
            Kind = EntityKind.Module
            Summary = []
            Members = []
            Examples = []
            Entities = []
        }
        let telemetry = {
            Id = "Axial.Telemetry"
            Name = "Telemetry"
            Kind = EntityKind.Namespace
            Summary = [ Documentation.markdown "Telemetry package orientation. [Start here](../guide.html)" ]
            Members = []
            Examples = []
            Entities = [ attribute; fiberTelemetry ]
        }
        let axial = {
            Id = "Axial"
            Name = "Axial"
            Kind = EntityKind.Namespace
            Summary = [ Documentation.text "Axial package orientation." ]
            Members = []
            Examples = []
            Entities = [ telemetry ]
        }
        let package : PackageModel = {
            Organization = ApiOrganizationModel.empty
            Version = "1.0"
            Entities = [ axial ]
            Scenarios = []
            Packages = [
                { Name = "Axial"; EntityIds = [ attribute.Id ]; Description = None }
                { Name = "Axial.Telemetry"; EntityIds = [ fiberTelemetry.Id ]; Description = None }
            ]
        }

        SiteBuilder.build {
            Pages = []
            Package = package
            Config = defaultSiteConfig
            Versions = []
            Theme = "light"
            RootPath = ""
            SiteRootPath = ""
            OutputDir = outputDir
        }

        let homepage = File.ReadAllText(Path.Combine(outputDir, "index.html"))
        Assert.Contains("href=\"api/packages/Axial.Telemetry.html\"", homepage)

        let packagePage = File.ReadAllText(Path.Combine(outputDir, "api", "packages", "Axial.Telemetry.html"))
        Assert.Contains("<title>Axial.Telemetry - FsLiveDocs</title>", packagePage)
        Assert.Contains(">Package<", packagePage)
        Assert.Contains("Telemetry package orientation.", packagePage)
        Assert.Contains("href=\"../../guide.html\"", packagePage)
        Assert.Contains("href=\"../Axial.Telemetry.FiberTelemetry.html\"", packagePage)
        Assert.DoesNotContain("href=\"../Axial.Telemetry.Attribute.html\"", packagePage)

        let parentPackagePage = File.ReadAllText(Path.Combine(outputDir, "api", "packages", "Axial.html"))
        Assert.Contains("Axial package orientation.", parentPackagePage)

        let namespacePage = File.ReadAllText(Path.Combine(outputDir, "api", "Axial.Telemetry.html"))
        Assert.Contains(">Attribute<", namespacePage)
        Assert.Contains(">FiberTelemetry<", namespacePage)

module PresentationTests =

    [<Fact>]
    let ``highlightSignatureHtml emphasizes common F# types`` () =
        let html = Presentation.highlightSignatureHtml "string option -> int list"

        Assert.Contains("<span class=\"text-secondary font-semibold\">string</span>", html)
        Assert.Contains("<span class=\"text-secondary font-semibold\">option</span>", html)
        Assert.Contains("<span class=\"text-secondary font-semibold\">list</span>", html)

    [<Fact>]
    let ``synopsis returns the first sentence from structured documentation`` () =
        let summary = Presentation.synopsis [ Documentation.text "Represents a parameter. Additional details follow." ]

        Assert.Equal("Represents a parameter.", summary)

    [<Fact>]
    let ``structured API references can target another documentation set`` () =
        let target =
            { Id = "Other.Api"
              Name = "Api"
              Kind = EntityKind.Module
              Summary = []
              Members = []
              Examples = []
              Entities = [] }

        let package: PackageModel =
            { Version = "1"
              Entities = [ target ]
              Scenarios = []
              Organization = ApiOrganizationModel.empty
              Packages = [] }

        let reference =
            { Kind = DocumentationNodeKind.SymbolReference
              Text = None
              Target = Some target.Id
              Language = None
              Children = [ Documentation.text "other API" ] }

        let html =
            Presentation.renderDocumentationHtmlWithTargets
                package
                (Map.ofList [ target.Id, "../../other/api/Other.Api.html" ])
                [ reference ]

        Assert.Equal("<a href=\"../../other/api/Other.Api.html\">other API</a>", html)

module DocumentationSetTests =

    let private site: SiteConfig =
        { RepoUrl = None
          SourceUrlPattern = None
          SourceBranch = None
          SiteName = Some "Shared"
          LogoText = None
          LogoPath = None
          LogoDarkPath = None
          LogoThemes = None
          ShowSiteName = None
          Stylesheet = None
          HeadHtml = None
          Themes = None
          Navigation =
              Some
                  [ { Label = "Docs"; Href = "/" }
                    { Label = "Handbook"; Href = "/handbook/" } ]
          FSharpPrelude = None
          CommentsProvider = None
          ExampleContext = None
          ExampleStatusBadges = None
          BlogFeedFullContent = None }

    let private configured id title source path projects isDefault sidebar api prelude : DocsSetConfig =
        { Id = id
          Title = Some title
          Source = Some source
          Path = path
          Projects = projects
          Default = Some isDefault
          Sidebar = Some sidebar
          Api = Some api
          FSharpPrelude = prelude }

    [<Fact>]
    let ``configured sets resolve defaults and most-specific source ownership`` () =
        let sets =
            DocsSet.resolve
                (Some "Shared")
                []
                None
                (Some
                    [ configured "public" "Public" "docs" None [] true true false None
                      configured
                          "internal"
                          "Internal"
                          "docs/internal"
                          (Some "team")
                          []
                          false
                          false
                          false
                          (Some "open System") ])

        Assert.Equal("", sets.[0].Path)
        Assert.Equal("team", sets.[1].Path)
        Assert.Equal(Some "internal", DocsSet.ownerOf sets "docs/internal/guide.md" |> Option.map _.Id)
        Assert.Equal(Some "public", DocsSet.ownerOf sets "docs/start.md" |> Option.map _.Id)
        Assert.Equal(Some "open System", sets.[1].FSharpPrelude)

    [<Fact>]
    let ``documentation set JSON uses the public camel-case configuration shape`` () =
        let json =
            """{"id":"sdk","title":"SDK","source":"guides","path":"","projects":["Sdk.fsproj"],"default":true,"sidebar":false,"api":true,"fSharpPrelude":"open Sdk"}"""

        let parsed = Json.deserialize Workspace.docsSetConfigCodec json

        Assert.Equal("sdk", parsed.Id)
        Assert.Equal(Some "SDK", parsed.Title)
        Assert.Equal<string list>([ "Sdk.fsproj" ], parsed.Projects)
        Assert.Equal(Some false, parsed.Sidebar)

    [<Fact>]
    let ``configured sets reject missing default duplicate routes and unsafe paths`` () =
        let noDefault =
            Assert.Throws<InvalidOperationException>(fun () ->
                DocsSet.resolve None [] None (Some [ configured "one" "One" "docs" None [] false true false None ])
                |> ignore)

        Assert.Contains("default", noDefault.Message)

        let duplicate =
            Assert.Throws<InvalidOperationException>(fun () ->
                DocsSet.resolve
                    None
                    []
                    None
                    (Some
                        [ configured "home" "Home" "docs" None [] true true false None
                          configured "one" "One" "one-docs" (Some "shared") [] false true false None
                          configured "two" "Two" "two-docs" (Some "shared") [] false true false None ])
                |> ignore)

        Assert.Contains("resolve to route", duplicate.Message)

        let unsafe =
            Assert.Throws<InvalidOperationException>(fun () ->
                DocsSet.resolve None [] None (Some [ configured "one" "One" "../docs" None [] true true false None ])
                |> ignore)

        Assert.Contains("unsafe", unsafe.Message)

    [<Fact>]
    let ``set guides are Markdown pages outside api, never images or text assets`` () =
        let root = Path.Combine("docs", "set")

        let files =
            [ "index.md"; "guide/Page.MD"; "api/Thing.md"; "content/img/logo.png"; "content/img/logo.svg"; "llms.txt" ]
            |> List.map (fun name -> Path.Combine(root, name.Replace('/', Path.DirectorySeparatorChar)))

        let guides = DocumentationSets.guideFiles root files |> List.map (fun path -> Path.GetRelativePath(root, path).Replace('\\', '/'))

        Assert.Equal<string list>([ "index.md"; "guide/Page.MD" ], guides)

    [<Fact>]
    let ``cross-set guide links validate against the global output inventory`` () =
        let root =
            Path.Combine(Path.GetTempPath(), "fslivedocs-links-" + Guid.NewGuid().ToString("N"))

        let publicRoot = Path.Combine(root, "public")
        let internalRoot = Path.Combine(root, "internal")
        Directory.CreateDirectory(publicRoot) |> ignore
        Directory.CreateDirectory(internalRoot) |> ignore
        let publicPage = Path.Combine(publicRoot, "index.md")
        let internalPage = Path.Combine(internalRoot, "index.md")
        File.WriteAllText(publicPage, "[Internal](internal/)")
        File.WriteAllText(internalPage, "# Internal")

        let package: PackageModel =
            { Version = "1.0.0"
              Entities = []
              Scenarios = []
              Organization = ApiOrganizationModel.empty
              Packages = [] }

        let outputs = set [ "index.html"; "internal/index.html" ]

        let scan source route identity files allowed =
            ContentProvider.scanDocsSet
                { SourceDir = source
                  SourceRootRelative = Path.GetRelativePath(root, source).Replace('\\', '/')
                  SnippetSourceDir = root
                  RepositoryRoot = root
                  Package = package
                  RoutePrefix = route
                  SemanticPrefix = identity
                  SiteRootPath = ""
                  AllowedOutputs = allowed
                  SemanticCode = SemanticCode.disabled
                  SiteConfig = SiteConfig.empty
                  ApiRoutes = Map.empty
                  Files = files }

        let rendered = scan publicRoot "" "public/" [ publicPage ] outputs |> List.head
        Assert.Contains("href=\"internal/index.html\"", rendered.ContentHtml)

        let broken =
            Assert.Throws<InvalidOperationException>(fun () ->
                scan publicRoot "" "public/" [ publicPage ] (set [ "index.html" ]) |> ignore)

        Assert.Contains("does not resolve", broken.Message)

    [<Fact>]
    let ``shared shell renders contextual routes isolated API sidebar and search identity`` () =
        let root =
            Path.Combine(Path.GetTempPath(), "fslivedocs-sets-" + Guid.NewGuid().ToString("N"))

        let output = Path.Combine(root, "output")
        Directory.CreateDirectory(root) |> ignore

        let entity id name =
            { Id = id
              Name = name
              Kind = EntityKind.Module
              Summary = []
              Members = []
              Examples = []
              Entities = [] }

        let publicEntity = entity "Public.Api" "Api"
        let internalEntity = entity "Internal.Api" "Api"

        let package: PackageModel =
            { Version = "2.0.0"
              Entities = [ publicEntity; internalEntity ]
              Scenarios = []
              Organization = ApiOrganizationModel.empty
              Packages =
                [ { Name = "Public"
                    EntityIds = [ publicEntity.Id ]
                    Description = None }
                  { Name = "Internal"
                    EntityIds = [ internalEntity.Id ]
                    Description = None } ] }

        let metadata title = ContentMetadata.empty title

        let page path title =
            { Metadata = metadata title
              ContentHtml = "<h1>" + title + "</h1>"
              Markdown = "# " + title
              FilePath = path + ".md"
              OutputPath = path + ".html"
              SectionOrder = 0 }

        let publicSet: ReleaseDocsSet =
            { Id = "public"
              Title = "Public"
              Source = "docs"
              Path = ""
              Projects = [ "Public.fsproj" ]
              IsDefault = true
              Sidebar = true
              Api = true
              ApiEntityIds = [ publicEntity.Id ]
              FSharpPrelude = None }

        let internalSet: ReleaseDocsSet =
            { Id = "internal"
              Title = "Internal"
              Source = "internal-docs"
              Path = "internal"
              Projects = [ "Internal.fsproj" ]
              IsDefault = false
              Sidebar = false
              Api = false
              ApiEntityIds = []
              FSharpPrelude = Some "open System" }

        let sites: SiteBuilder.DocsSetSite list =
            [ { Set = publicSet
                Package = package
                Pages = [ page "index" "Public home" ] }
              { Set = internalSet
                Package = package
                Pages = [ page "internal/index" "Internal home" ] } ]

        SiteBuilder.buildDocsSets package.Version sites site [ package.Version ] "light" output

        let publicHtml = File.ReadAllText(Path.Combine(output, "index.html"))
        let internalHtml = File.ReadAllText(Path.Combine(output, "internal", "index.html"))
        Assert.Contains("data-docs-set-id=\"public\"", publicHtml)
        Assert.Contains("data-docs-set-link=\"internal\"", publicHtml)
        Assert.Contains("Documentation Set:Public", publicHtml)
        Assert.Contains("data-docs-set-id=\"internal\"", internalHtml)
        Assert.DoesNotContain("id=\"sidebar-root\"", internalHtml)
        Assert.True(File.Exists(Path.Combine(output, "api", "index.html")))
        Assert.True(File.Exists(Path.Combine(output, "api", publicEntity.Id + ".html")))
        Assert.False(File.Exists(Path.Combine(output, "api", internalEntity.Id + ".html")))
        Assert.False(Directory.Exists(Path.Combine(output, "internal", "api")))

    [<Fact>]
    let ``history switching keeps an exact set page then falls back to the set root`` () =
        let root =
            Path.Combine(Path.GetTempPath(), "fslivedocs-set-history-" + Guid.NewGuid().ToString("N"))

        let output = Path.Combine(root, "output")

        let package version : PackageModel =
            { Version = version
              Entities = []
              Scenarios = []
              Organization = ApiOrganizationModel.empty
              Packages = [] }

        let metadata title = ContentMetadata.empty title

        let set: ReleaseDocsSet =
            { Id = "handbook"
              Title = "Handbook"
              Source = "handbook"
              Path = "handbook"
              Projects = []
              IsDefault = false
              Sidebar = true
              Api = false
              ApiEntityIds = []
              FSharpPrelude = None }

        let homeSet: ReleaseDocsSet =
            { set with
                Id = "home"
                Title = "Home"
                Source = "docs"
                Path = ""
                IsDefault = true }

        let page path title =
            { Metadata = metadata title
              ContentHtml = "<h1>" + title + "</h1>"
              Markdown = "# " + title
              FilePath = path + ".md"
              OutputPath = path + ".html"
              SectionOrder = 0 }

        let versionSite version includeGuide : SiteBuilder.DocsSetVersionSite =
            let model = package version

            { Version = version
              Package = model
              StaticRoot = None
              UsesDocumentationSets = true
              Sets =
                [ { Set = homeSet
                    Package = model
                    Pages = [ page "index" "Home" ] }
                  { Set = set
                    Package = model
                    Pages =
                      [ yield page "handbook/index" "Handbook"
                        if includeGuide then
                            yield page "handbook/guide" "Guide" ] } ] }

        let current = versionSite "2.0.0" true
        let old = versionSite "1.0.0" true
        let oldest = versionSite "0.9.0" false

        SiteBuilder.buildDocsSetsHistory current.Version [ current; old; oldest ] site "light" output

        let homepage = File.ReadAllText(Path.Combine(output, "index.html"))
        Assert.Contains("<h1>Home</h1>", homepage)

        let guide = File.ReadAllText(Path.Combine(output, "handbook", "guide.html"))
        Assert.Contains("href=\"../history/1.0.0/handbook/guide.html\"", guide)
        Assert.Contains("href=\"../history/0.9.0/handbook/index.html\"", guide)

        let historicalGuide =
            File.ReadAllText(Path.Combine(output, "history", "1.0.0", "handbook", "guide.html"))

        Assert.Contains("href=\"../../../handbook/guide.html\"", historicalGuide)
        Assert.Contains("href=\"../../../history/1.0.0/index.html\"", historicalGuide)
        Assert.Contains("href=\"../../../history/1.0.0/handbook/\"", historicalGuide)
        Assert.DoesNotContain("href=\"../../../index.html\"", historicalGuide)

    [<Fact>]
    let ``legacy history writes fallbacks for pages absent from another release`` () =
        let root =
            Path.Combine(Path.GetTempPath(), "fslivedocs-legacy-fallback-" + Guid.NewGuid().ToString("N"))

        let output = Path.Combine(root, "output")
        let metadata title = ContentMetadata.empty title
        let page path title =
            { Metadata = metadata title
              ContentHtml = "<h1>" + title + "</h1>"
              Markdown = "# " + title
              FilePath = path + ".md"
              OutputPath = path + ".html"
              SectionOrder = 0 }
        let entity =
            { Id = "New.Api"
              Name = "Api"
              Kind = EntityKind.Module
              Summary = []
              Members = []
              Examples = []
              Entities = [] }
        let releaseSet entityIds : ReleaseDocsSet =
            { Id = "default"
              Title = "Docs"
              Source = "docs"
              Path = ""
              Projects = []
              IsDefault = true
              Sidebar = true
              Api = true
              ApiEntityIds = entityIds
              FSharpPrelude = None }
        let versionSite version pages entities : SiteBuilder.DocsSetVersionSite =
            let model : PackageModel =
                { Version = version
                  Entities = entities
                  Scenarios = []
                  Organization = ApiOrganizationModel.empty
                  Packages = [] }
            { Version = version
              Package = model
              Sets = [ { Set = releaseSet (entities |> List.map _.Id); Package = model; Pages = pages } ]
              StaticRoot = None
              UsesDocumentationSets = false }

        let current = versionSite "2.0.0" [ page "index" "Home"; page "new-guide" "New guide" ] [ entity ]
        let old = versionSite "1.0.0" [ page "index" "Old home" ] []
        SiteBuilder.buildDocsSetsHistory current.Version [ current; old ] site "light" output

        let fallback = Path.Combine(output, "history", "1.0.0", "new-guide.html")
        Assert.True(File.Exists fallback)
        Assert.Contains("href=\"index.html\"", File.ReadAllText fallback)

        let apiFallback = Path.Combine(output, "history", "1.0.0", "api", "New.Api.html")
        Assert.True(File.Exists apiFallback)
        Assert.Contains("href=\"../api.html\"", File.ReadAllText apiFallback)

    [<Fact>]
    let ``legacy history version links use the written file for generic family members`` () =
        let root = Path.Combine(Path.GetTempPath(), "fslivedocs-generic-history-" + Guid.NewGuid().ToString("N"))
        let output = Path.Combine(root, "output")
        let entity id =
            { Id = id
              Name = "Widget"
              Kind = EntityKind.Type
              Summary = []
              Members = []
              Examples = []
              Entities = [] }
        let entities = [ entity "Example.Widget`1"; entity "Example.Widget`2" ]
        let package version =
            { Version = version
              Entities = entities
              Scenarios = []
              Organization = ApiOrganizationModel.derive entities
              Packages = [] }
        let releaseSet =
            { Id = "default"
              Title = "Docs"
              Source = "docs"
              Path = ""
              Projects = []
              IsDefault = true
              Sidebar = true
              Api = true
              ApiEntityIds = entities |> List.map _.Id
              FSharpPrelude = None }
        let versionSite version : SiteBuilder.DocsSetVersionSite =
            let model = package version
            { Version = version
              Package = model
              Sets = [ { Set = releaseSet; Package = model; Pages = [] } ]
              StaticRoot = None
              UsesDocumentationSets = false }

        SiteBuilder.buildDocsSetsHistory "2.0.0" [ versionSite "2.0.0"; versionSite "1.0.0" ] site "light" output

        let oldPage = File.ReadAllText(Path.Combine(output, "history", "1.0.0", "api", "Example.Widget`1.html"))
        Assert.Contains("href=\"../../../api/Example.Widget`1.html\"", oldPage)
        Assert.Contains("href=\"../../../history/1.0.0/api/Example.Widget`1.html\"", oldPage)
        Assert.DoesNotContain("href=\"../../../api/Example.Widget.html\"", oldPage)

    [<Fact>]
    let ``content schema two captures resolved set and page identity`` () =
        let root =
            Path.Combine(Path.GetTempPath(), "fslivedocs-capsule-" + Guid.NewGuid().ToString("N"))

        Directory.CreateDirectory(root) |> ignore
        let capsule = Path.Combine(root, "sets.zip")

        let package: PackageModel =
            { Version = "2.0.0"
              Entities = []
              Scenarios = []
              Organization = ApiOrganizationModel.empty
              Packages = [] }

        let api: ApiModelArtifact =
            { SchemaVersion = History.ApiModelSchemaVersion
              Package = package }

        let semantic: SemanticDocumentationArtifact =
            { SchemaVersion = History.SemanticSchemaVersion
              Prelude = ""
              Pages = [] }

        let metadata = ContentMetadata.empty "Home"

        let set: ReleaseDocsSet =
            { Id = "handbook"
              Title = "Handbook"
              Source = "handbook"
              Path = ""
              Projects = []
              IsDefault = true
              Sidebar = true
              Api = false
              ApiEntityIds = []
              FSharpPrelude = Some "open System" }

        let page =
            { SourcePath = "index.md"
              SetId = set.Id
              Metadata = metadata
              Markdown = "# Home\n\n[source](../src/Foo.cs)" }

        let siteWithSourceLinks =
            { site with
                SourceUrlPattern = Some "https://bitbucket.org/org/repo/src/{branch}/{path}"
                SourceBranch = Some "master"
                BlogFeedFullContent = Some true }

        ReleaseCapsule.createWithDocsSets capsule "revision" "0.5.0" api semantic siteWithSourceLinks [ set ] [ page ] []
        |> ignore

        let manifest, _, _, content, _ = ReleaseCapsule.load capsule
        Assert.Equal(ReleaseCapsule.ContentSchemaVersion, manifest.Content.SchemaVersion)
        Assert.True(content.UsesDocumentationSets)
        Assert.Equal("handbook", content.DocsSets.Head.Source)
        Assert.Equal("handbook", content.Pages.Head.SetId)
        Assert.Equal(Some "open System", content.DocsSets.Head.FSharpPrelude)
        Assert.Equal(Some "https://bitbucket.org/org/repo/src/{branch}/{path}", content.Site.SourceUrlPattern)
        Assert.Equal(Some "master", content.Site.SourceBranch)
        Assert.Equal(Some true, content.Site.BlogFeedFullContent)

        let materialized = Path.Combine(root, "materialized")
        let capturedPackage, capturedSemantic, capturedContent =
            ReleaseCapsule.materializeContentWithSets capsule materialized
        let prepared =
            DocumentationSets.prepareCapturedWithSourceLinks capturedContent.Site materialized capturedContent capturedPackage capturedSemantic ""
        let capturedHome = prepared.Sites.Head.Pages |> List.tryFind (fun candidate -> candidate.OutputPath = "index.html")
        Assert.True(capturedHome.IsSome, "The authored docs-set homepage must survive capsule materialization.")
        Assert.Contains("Home", capturedHome.Value.ContentHtml)
        Assert.Contains("href=\"https://bitbucket.org/org/repo/src/master/src/Foo.cs\"", capturedHome.Value.ContentHtml)

    /// Writes a capsule whose content component is the given legacy payload, byte for byte.
    let private writeLegacyContentCapsule (contentSchema: int) (contentBytes: byte array) =
        let root =
            Path.Combine(Path.GetTempPath(), "fslivedocs-v1-" + Guid.NewGuid().ToString("N"))

        Directory.CreateDirectory(root) |> ignore
        let capsule = Path.Combine(root, "legacy.zip")

        let package: PackageModel =
            { Version = "1.0.0"
              Entities = []
              Scenarios = []
              Organization = ApiOrganizationModel.empty
              Packages = [] }

        let api: ApiModelArtifact =
            { SchemaVersion = History.ApiModelSchemaVersion
              Package = package }

        let semantic: SemanticDocumentationArtifact =
            { SchemaVersion = History.SemanticSchemaVersion
              Prelude = "open System"
              Pages = [] }

        let apiBytes = Json.serialize Codecs.apiModelArtifact api |> Text.Encoding.UTF8.GetBytes
        let semanticBytes = Json.serialize Codecs.semanticArtifact semantic |> Text.Encoding.UTF8.GetBytes

        let releaseComponent schema path (value: byte array) : ReleaseComponent =
            { SchemaVersion = schema
              Path = path
              Sha256 = Convert.ToHexString(Security.Cryptography.SHA256.HashData value).ToLowerInvariant()
              Size = int64 value.Length }

        let manifest: ReleaseCapsuleManifest =
            { SchemaVersion = ReleaseCapsule.ManifestSchemaVersion
              ProductVersion = package.Version
              SourceRevision = "revision"
              CaptureToolVersion = "0.4.1"
              Api = releaseComponent api.SchemaVersion "api.json" apiBytes
              Semantic = releaseComponent semantic.SchemaVersion "semantic.json" semanticBytes
              Content = releaseComponent contentSchema "content.json" contentBytes }

        let manifestBytes = Json.serialize Codecs.releaseCapsuleManifest manifest |> Text.Encoding.UTF8.GetBytes

        use archive =
            System.IO.Compression.ZipFile.Open(capsule, System.IO.Compression.ZipArchiveMode.Create)

        for name, value in
            [ "api.json", apiBytes
              "content.json", contentBytes
              "manifest.json", manifestBytes
              "semantic.json", semanticBytes ] do
            let entry = archive.CreateEntry(name)
            use stream = entry.Open()
            stream.Write(value, 0, value.Length)

        archive.Dispose()
        capsule

    [<Fact>]
    let ``content schema one migrates deterministically to the implicit default set`` () =
        let contentBytes =
            Text.Encoding.UTF8.GetBytes(
                """{"SchemaVersion":1,"Pages":[{"SourcePath":"index.md","Metadata":{"Title":"Home","Type":null,"Project":null,"TargetFramework":null,"Platform":null},"Markdown":"# Home"}],"Assets":[],"Site":{"RepoUrl":null,"SiteName":"Legacy","LogoText":null,"LogoPath":null,"LogoDarkPath":null,"ShowSiteName":null,"Stylesheet":null,"Themes":null,"Navigation":null,"FSharpPrelude":null}}"""
            )

        let capsule = writeLegacyContentCapsule 1 contentBytes

        let _, _, _, content, _ = ReleaseCapsule.load capsule
        Assert.False(content.UsesDocumentationSets)
        Assert.Equal(DocsSet.DefaultId, content.DocsSets.Head.Id)
        Assert.Equal("docs", content.DocsSets.Head.Source)
        Assert.Equal(DocsSet.DefaultId, content.Pages.Head.SetId)
        Assert.Equal(Some "open System", content.DocsSets.Head.FSharpPrelude)
        let metadata = content.Pages.Head.Metadata
        Assert.Equal(None, metadata.Date)
        Assert.Empty(metadata.Tags)
        Assert.False(metadata.Draft)
        Assert.False(metadata.Comments)
        Assert.Equal(None, metadata.BlogList)
        Assert.Equal(None, content.Site.CommentsProvider)

    [<Fact>]
    let ``content schema three migration adds explicit source URL defaults`` () =
        let fixture = Path.Combine(AppContext.BaseDirectory, "Fixtures", "content-schema-2.json")
        let root = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText fixture).AsObject()
        root["SchemaVersion"] <- System.Text.Json.Nodes.JsonValue.Create(3)
        let page = root["Pages"].AsArray().[0]
        let metadata = page["Metadata"].AsObject()
        metadata["Date"] <- null
        metadata["Tags"] <- System.Text.Json.Nodes.JsonArray()
        metadata["Category"] <- null
        metadata["Draft"] <- System.Text.Json.Nodes.JsonValue.Create(false)
        metadata["Summary"] <- null
        metadata["Slug"] <- null
        metadata["Series"] <- null
        metadata["SeriesOrder"] <- null
        metadata["Comments"] <- System.Text.Json.Nodes.JsonValue.Create(false)
        metadata["BlogList"] <- null
        root["Site"].AsObject()["CommentsProvider"] <- null
        let capsule = writeLegacyContentCapsule 3 (Text.Encoding.UTF8.GetBytes(root.ToJsonString()))

        let _, _, _, content, _ = ReleaseCapsule.load capsule

        Assert.Equal(ReleaseCapsule.ContentSchemaVersion, content.SchemaVersion)
        Assert.Equal(None, content.Site.SourceUrlPattern)
        Assert.Equal(None, content.Site.SourceBranch)

    [<Fact>]
    let ``content schema four migrates example context opt-outs explicitly`` () =
        let fixture = Path.Combine(AppContext.BaseDirectory, "Fixtures", "content-schema-2.json")
        let root = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText fixture).AsObject()
        root["SchemaVersion"] <- System.Text.Json.Nodes.JsonValue.Create(4)
        let metadata = root["Pages"].AsArray().[0].["Metadata"].AsObject()
        metadata["Date"] <- null
        metadata["Tags"] <- System.Text.Json.Nodes.JsonArray()
        metadata["Category"] <- null
        metadata["Draft"] <- System.Text.Json.Nodes.JsonValue.Create(false)
        for name in [ "Summary"; "Slug"; "Series"; "SeriesOrder"; "BlogList" ] do metadata[name] <- null
        for name in [ "Draft"; "Comments" ] do metadata[name] <- System.Text.Json.Nodes.JsonValue.Create(false)
        let site = root["Site"].AsObject()
        site["CommentsProvider"] <- null
        site["SourceUrlPattern"] <- null
        site["SourceBranch"] <- null
        let capsule = writeLegacyContentCapsule 4 (Text.Encoding.UTF8.GetBytes(root.ToJsonString()))
        let _, _, _, content, _ = ReleaseCapsule.load capsule
        Assert.Equal(ReleaseCapsule.ContentSchemaVersion, content.SchemaVersion)
        Assert.Equal(None, content.Site.ExampleContext)
        Assert.Equal(None, content.Site.ExampleStatusBadges)
        Assert.Equal(None, content.Pages.Head.Metadata.ExampleContext)

    [<Theory>]
    [<InlineData(5)>]
    [<InlineData(6)>]
    let ``recent content schemas migrate missing site switches`` (version: int) =
        let fixture = Path.Combine(AppContext.BaseDirectory, "Fixtures", "content-schema-2.json")
        let root = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText fixture).AsObject()
        root["SchemaVersion"] <- System.Text.Json.Nodes.JsonValue.Create(version)
        let metadata = root["Pages"].AsArray().[0].["Metadata"].AsObject()
        for name in [ "Date"; "Category"; "Summary"; "Slug"; "Series"; "SeriesOrder"; "BlogList"; "ExampleContext" ] do metadata[name] <- null
        metadata["Tags"] <- System.Text.Json.Nodes.JsonArray()
        for name in [ "Draft"; "Comments" ] do metadata[name] <- System.Text.Json.Nodes.JsonValue.Create(false)
        let site = root["Site"].AsObject()
        for name in [ "CommentsProvider"; "SourceUrlPattern"; "SourceBranch"; "ExampleContext" ] do site[name] <- null
        if version = 6 then site["ExampleStatusBadges"] <- System.Text.Json.Nodes.JsonValue.Create(false)
        let capsule = writeLegacyContentCapsule version (Text.Encoding.UTF8.GetBytes(root.ToJsonString()))
        let _, _, _, content, _ = ReleaseCapsule.load capsule
        Assert.Equal((if version = 6 then Some false else None), content.Site.ExampleStatusBadges)
        Assert.Equal(None, content.Site.BlogFeedFullContent)

    [<Fact>]
    let ``content schema two fixture migrates with explicit blog defaults`` () =
        let fixture = Path.Combine(AppContext.BaseDirectory, "Fixtures", "content-schema-2.json")
        let capsule = writeLegacyContentCapsule 2 (File.ReadAllBytes fixture)

        let _, _, _, content, _ = ReleaseCapsule.load capsule

        Assert.Equal(ReleaseCapsule.ContentSchemaVersion, content.SchemaVersion)
        Assert.True(content.UsesDocumentationSets)
        Assert.Equal("handbook", content.Pages.Head.SetId)
        Assert.Equal(Some "Schema two", content.Site.SiteName)
        let metadata = content.Pages.Head.Metadata
        Assert.Equal("Handbook", metadata.Title)
        Assert.Equal(None, metadata.Date)
        Assert.Empty(metadata.Tags)
        Assert.Equal(None, metadata.Category)
        Assert.False(metadata.Draft)
        Assert.Equal(None, metadata.Summary)
        Assert.Equal(None, metadata.Slug)
        Assert.Equal(None, metadata.Series)
        Assert.Equal(None, metadata.SeriesOrder)
        Assert.False(metadata.Comments)
        Assert.Equal(None, metadata.BlogList)
        Assert.Equal(None, content.Site.CommentsProvider)

module BlogTests =

    let private blogSiteConfig = SiteConfig.empty

    let private post title date draft series order =
        let metadata =
            { ContentMetadata.empty title with
                Date = Some(DateOnly.Parse date)
                Draft = draft
                Tags = [ "fsharp" ]
                Category = Some "news"
                Series = series
                SeriesOrder = order }
        { Metadata = metadata
          ContentHtml = "<p>One two three.</p>"
          Markdown = "One two three."
          FilePath = title + ".md"
          OutputPath = "blog/" + title.ToLowerInvariant() + "/index.html"
          SectionOrder = 0 }

    [<Fact>]
    let ``blog indices exclude drafts and series navigation overrides chronology`` () =
        let older = post "Older" "2026-01-01" false (Some "Guide") (Some 1)
        let newer = post "Newer" "2026-01-03" false (Some "Guide") (Some 2)
        let draft = post "Draft" "2026-01-04" true None None
        let index = Blog.buildPostIndex false [ older; newer; draft ]
        let series = Blog.buildSeriesIndex false [ older; newer; draft ]
        let navigation = Blog.navigation newer index series

        Assert.True([ "Newer"; "Older" ] = (index.ByDateDesc |> List.map _.Metadata.Title))
        Assert.Equal(2, index.ByTag.["fsharp"].Length)
        Assert.Equal(Some "Older", navigation.Prev |> Option.map _.Metadata.Title)
        Assert.Equal(Some(2, 2), navigation.SeriesPart)

    [<Fact>]
    let ``giscus comments provider is read from site configuration json`` () =
        let json = """{ "siteName": "Blog", "projects": ["a.fsproj"], "sourceUrlPattern": "https://bitbucket.org/org/repo/src/{branch}/{path}", "sourceBranch": "master", "fSharpPrelude": "open System", "navigation": [ { "label": "Home", "href": "index.html" } ], "commentsProvider": { "kind": "giscus", "repo": "owner/repo", "repoId": "repo-id", "category": "Announcements", "categoryId": "category-id", "theme": "dark" } }"""
        let config = Reified.Json.deserialize Workspace.siteConfigCodec json
        let expected =
            Giscus
                { Repo = "owner/repo"
                  RepoId = "repo-id"
                  Category = "Announcements"
                  CategoryId = "category-id"
                  Theme = Some "dark" }
        Assert.Equal(Some "Blog", config.SiteName)
        Assert.Equal(Some "https://bitbucket.org/org/repo/src/{branch}/{path}", config.SourceUrlPattern)
        Assert.Equal(Some "master", config.SourceBranch)
        Assert.Equal(Some "open System", config.FSharpPrelude)
        Assert.Equal(Some [ { Label = "Home"; Href = "index.html" } ], config.Navigation)
        Assert.Equal(Some expected, config.CommentsProvider)
        let custom = Reified.Json.deserialize Workspace.siteConfigCodec """{ "commentsProvider": { "kind": "custom", "html": "<div id=\"x\"></div>" } }"""
        Assert.Equal(Some(Custom "<div id=\"x\"></div>"), custom.CommentsProvider)
        Assert.ThrowsAny<exn>(fun () ->
            Reified.Json.deserialize Workspace.siteConfigCodec """{ "commentsProvider": { "kind": "giscus" } }""" |> ignore)
        |> ignore

    let private renderContext pages config : SiteBuilder.SiteRenderContext =
        { AllPages = pages
          Package = { Version = "1.0"; Entities = []; Scenarios = []; Packages = [] ; Organization = ApiOrganizationModel.empty }
          Config = config
          Versions = []
          Theme = "light"
          RootPath = "../"
          SiteRootPath = "../" }

    [<Fact>]
    let ``comments render a provider-agnostic toggle with a runtime count placeholder`` () =
        let page = { post "Commented" "2026-01-01" false None None with Metadata = { (post "Commented" "2026-01-01" false None None).Metadata with Comments = true } }
        let giscus =
            { blogSiteConfig with
                CommentsProvider = Some(Giscus { Repo = "o/r"; RepoId = "rid"; Category = "c"; CategoryId = "cid"; Theme = None }) }
        let html = SiteBuilder.renderPage page (renderContext [ page ] giscus)
        Assert.Contains("class=\"livedocs-comments-toggle", html)
        Assert.Contains("class=\"livedocs-comments-count\" data-state=\"loading\"", html)
        Assert.Contains("id=\"livedocs-comments-embed\"", html)
        Assert.Contains("data-emit-metadata=\"1\"", html)
        Assert.Contains("event.origin!=='https://giscus.app'", html)

        let custom = { blogSiteConfig with CommentsProvider = Some(Custom "<div class=\"my-embed\"></div>") }
        let customHtml = SiteBuilder.renderPage page (renderContext [ page ] custom)
        Assert.Contains("class=\"livedocs-comments-toggle", customHtml)
        Assert.Contains("<div id=\"livedocs-comments-embed\" class=\"livedocs-comments-embed mt-4\"><div class=\"my-embed\"></div></div>", customHtml)

        let uncommented = SiteBuilder.renderPage (post "Quiet" "2026-01-01" false None None) (renderContext [ page ] giscus)
        Assert.DoesNotContain("livedocs-comments-toggle", uncommented)

    [<Fact>]
    let ``posts and series-nav shortcodes expand from real markdown but not inside code`` () =
        let html (markdown: string) = Markdig.Markdown.ToHtml(markdown, ContentProvider.pipeline, null)
        let first = { post "First" "2026-01-01" false (Some "Guide") (Some 1) with OutputPath = "blog/first/index.html"; Markdown = "Opening words." }
        let second = { post "Second" "2026-01-02" false (Some "Guide") (Some 2) with OutputPath = "blog/second/index.html"; Markdown = "Later words." }
        let markdown = "{{< series-nav >}}\n\n{{< posts tag=\"fsharp\" limit=\"1\" >}}\n\nWrite `{{< posts >}}` to list posts."
        let page = { second with ContentHtml = html markdown; Markdown = markdown }
        let rendered = SiteBuilder.renderPage page (renderContext [ first; second ] blogSiteConfig)
        Assert.Contains("<ol class=\"livedocs-series-nav\">", rendered)
        Assert.Contains("Part 1: First</a>", rendered)
        Assert.Contains("<ul class=\"livedocs-post-list\"><li><a href=\"../blog/second/index.html\">Second</a></li></ul>", rendered)
        Assert.Contains("<code>{{&lt; posts &gt;}}</code>", rendered)

        let news =
            { ContentMetadata.empty "News" with
                BlogList = Some { Layout = Some "preview"; Show = []; Limit = Some 2; Tag = None; Category = None } }
        let newsPage =
            { Metadata = news
              ContentHtml = html "{{< posts >}}"
              Markdown = "{{< posts >}}"
              FilePath = "news.md"
              OutputPath = "news.html"
              SectionOrder = 0 }
        let newsHtml = SiteBuilder.renderPage newsPage (renderContext [ first; second ] blogSiteConfig)
        Assert.Contains("livedocs-post-list-preview", newsHtml)
        Assert.Contains("<p>Later words.</p>", newsHtml)
        Assert.Contains("min read</span>", newsHtml)

    [<Fact>]
    let ``series-nav on a page without a series is reported`` () =
        let orphan = { post "Orphan" "2026-01-01" false None None with Markdown = "Intro\n\n{{< series-nav >}}"; FilePath = "docs/orphan.md" }
        let member' = { post "Member" "2026-01-02" false (Some "Guide") (Some 1) with Markdown = "{{< series-nav >}}" }
        let documented = { post "Docs" "2026-01-03" false None None with Markdown = "Use `{{< series-nav >}}` in a post.\n\n```markdown\n{{< series-nav >}}\n```" }
        let warnings = Blog.diagnostics [ orphan; member'; documented ]
        let warning = Assert.Single(warnings)
        Assert.StartsWith("docs/orphan.md:", warning)
        Assert.Contains("series-nav", warning)

    [<Fact>]
    let ``excerpt and reading time come from the canonical markdown`` () =
        let prose = String.replicate 250 "word "
        let markdown = "# Title\n\n{{< posts limit=\"3\" >}}\n\nFirst **bold** paragraph with `code`.\n\nSecond paragraph " + prose + "\n\n```fsharp\n" + String.replicate 500 "let x = 1\n" + "```\n"
        let page = { post "Post" "2026-01-01" false None None with Markdown = markdown; ContentHtml = "<p>ignored html text</p>" }
        Assert.Equal("First bold paragraph with code.", Blog.excerpt page)
        Assert.Equal(2, Blog.estimatedReadingMinutes page)
        Assert.Equal("Authored", Blog.excerpt { page with Metadata = { page.Metadata with Summary = Some "Authored" } })

        let long = { page with Markdown = String.replicate 60 "lengthy " }
        let text = Blog.excerpt long
        Assert.EndsWith("lengthy...", text)
        Assert.True(text.Length <= 240)

    [<Fact>]
    let ``status comments in fences never become blog prose or feed excerpts`` () =
        let source = "```fsharp\nlet value = 1\n```\n\n" + String.replicate 199 "word "
        let block = DocumentationDiscovery.discoverMarkdown "post.md" None source |> List.head
        let semantic = { Id = block.Id; SourceHash = block.SourceHash; ContextHash = DocumentationDiscovery.contextHash "" [ block ]; Lines = []; Tooltips = []; Diagnostics = []; ExampleContext = None }
        let options = { SemanticCode.defaults with Artifact = Some { SchemaVersion = History.SemanticSchemaVersion; Prelude = ""; Pages = [ { SourcePath = "post.md"; Blocks = [ semantic ] } ] } }
        let page = { post "Post" "2026-01-01" false None None with Markdown = SemanticCode.formatMarkdownFences options "post.md" source }
        Assert.StartsWith("word word", Blog.excerpt page)
        Assert.DoesNotContain("verified", Blog.excerpt page)
        Assert.Equal(1, Blog.estimatedReadingMinutes page)

    [<Theory>]
    [<InlineData("{}", false)>]
    [<InlineData("{\"blogFeedFullContent\":false}", false)>]
    [<InlineData("{\"blogFeedFullContent\":true}", true)>]
    let ``generated blog pages use the site layout relative links and a relative feed`` (settings: string) (fullContent: bool) =
        let outputDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))
        let config = Json.deserialize (Json.compile SiteSchema.siteConfigFile) settings
        let bodyHtml = "<p><a href=\"../about.html\">Full &amp; formatted body.</a></p>"
        let posts =
            [ for day in 1 .. 12 ->
                let page = post $"Post{day}" $"2026-01-{day:D2}" false (if day <= 2 then Some "Guide" else None) (if day <= 2 then Some day else None)
                { page with OutputPath = $"blog/post{day}.html"; Markdown = $"Body of post {day}."; ContentHtml = bodyHtml } ]

        SiteBuilder.build {
            Pages = posts
            Package = { Version = "1.0"; Entities = []; Scenarios = []; Packages = [] ; Organization = ApiOrganizationModel.empty }
            Config = { config with SiteName = Some "Layout Marker Site & Co" }
            Versions = []
            Theme = "light"
            RootPath = ""
            SiteRootPath = ""
            OutputDir = outputDir
        }

        let read (path: string) = File.ReadAllText(Path.Combine(outputDir, path))
        let index = read "blog/index.html"
        let second = read "blog/page/2/index.html"
        let tag = read "blog/tags/fsharp.html"
        let series = read "blog/series/guide.html"
        let feed = read "blog/feed.xml"

        for html in [ index; second; tag; series ] do
            Assert.Contains("Layout Marker Site", html)
            Assert.Contains("daisyui", html)
            Assert.DoesNotContain("href=\"/blog", html)
        Assert.Contains("href=\"../blog/post12.html\"", index)
        Assert.Contains("href=\"../blog/page/2/index.html\">← Older posts", index)
        Assert.DoesNotContain("Newer posts", index)
        Assert.Contains("href=\"../../../blog/index.html\">Newer posts →", second)
        Assert.Contains("href=\"../../../blog/post1.html\"", second)
        Assert.Contains("href=\"../../blog/post1.html\"", series)
        Assert.Contains("Part 2 of 2", series)
        Assert.Contains("<link rel=\"alternate\" type=\"text/html\" href=\"../blog/post12.html\"/>", feed)
        Assert.Contains("<link rel=\"self\" type=\"application/atom+xml\" href=\"feed.xml\"/>", feed)
        Assert.Contains("<updated>2026-01-12T00:00:00Z</updated>", feed)
        Assert.DoesNotContain("href=\"/", feed)
        let atom = Xml.Linq.XNamespace.Get("http://www.w3.org/2005/Atom")
        let root = Xml.Linq.XDocument.Parse(feed).Root
        Assert.Equal("Layout Marker Site & Co", root.Element(atom + "title").Value)
        let entry = root.Element(atom + "entry")
        Assert.Equal("Body of post 12.", entry.Element(atom + "summary").Value)
        let content = entry.Element(atom + "content")
        if fullContent then
            Assert.Equal("html", content.Attribute(Xml.Linq.XName.Get("type")).Value)
            Assert.Equal("../blog/post12.html", content.Attribute(Xml.Linq.XNamespace.Xml + "base").Value)
            Assert.Equal(bodyHtml, content.Value)
        else
            Assert.Null(content)

    [<Fact>]
    let ``blog frontmatter parses all optional metadata`` () =
        let source = "---\ntitle: Post\ndate: 2026-09-14\ntags: [fsharp, docs]\ncategory: news\ndraft: true\nsummary: A post\nslug: stable-post\nseries: Guide\nseriesOrder: 2\ncomments: true\nblogList:\n  layout: preview\n  limit: 6\n  show: [date, summary, tags]\n---\nBody"
        let metadata, body = ContentProvider.parseFrontMatter source |> Option.get
        Assert.Equal(Some(DateOnly(2026, 9, 14)), metadata.Date)
        Assert.True([ "fsharp"; "docs" ] = metadata.Tags)
        Assert.True(metadata.Draft)
        Assert.Equal(Some "stable-post", metadata.Slug)
        Assert.Equal(Some 2, metadata.SeriesOrder)
        Assert.True(metadata.Comments)
        Assert.Equal(Some "preview", metadata.BlogList |> Option.bind _.Layout)
        Assert.Equal(Some 6, metadata.BlogList |> Option.bind _.Limit)
        Assert.Equal("Body", body)

    [<Fact>]
    let ``blog frontmatter without lists yields empty lists`` () =
        let metadata, _ = ContentProvider.parseFrontMatter "---\ntitle: Post\ndate: 2026-09-14\nblogList:\n  layout: preview\n---\nBody" |> Option.get
        Assert.Empty(metadata.Tags)
        Assert.Equal(Some [], metadata.BlogList |> Option.map _.Show)
        let index = Blog.buildPostIndex false [ { Metadata = metadata; ContentHtml = ""; Markdown = "Body"; FilePath = "post.md"; OutputPath = "blog/post/index.html"; SectionOrder = 0 } ]
        Assert.Single(index.ByDateDesc) |> ignore
        Assert.Empty(index.ByTag)

module WorkspaceTests =

    let private tempFile extension =
        Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + extension)

    [<Fact>]
    let ``writeIfChanged creates a missing file and its directory`` () =
        let root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))
        let path = Path.Combine(root, "nested", "file.txt")

        Workspace.writeIfChanged path "hello"

        Assert.True(File.Exists path)
        Assert.Equal("hello\n", File.ReadAllText path)

    [<Fact>]
    let ``writeIfChanged does not rewrite a file whose normalized content already matches`` () =
        let path = tempFile ".txt"
        File.WriteAllText(path, "hello\n")
        let before = File.GetLastWriteTimeUtc path
        System.Threading.Thread.Sleep 20

        Workspace.writeIfChanged path "hello"

        Assert.Equal(before, File.GetLastWriteTimeUtc path)
        Assert.Equal("hello\n", File.ReadAllText path)

    [<Fact>]
    let ``writeIfChanged rewrites a file whose normalized content differs`` () =
        let path = tempFile ".txt"
        File.WriteAllText(path, "old\n")

        Workspace.writeIfChanged path "new"

        Assert.Equal("new\n", File.ReadAllText path)

module ApiOrganizationTests =

    open FsLiveDocs.Renderer.SiteBuilder

    let private entity id name kind members : EntityModel =
        { Id = id; Name = name; Kind = kind; Summary = []; Members = members; Examples = []; Entities = [] }

    let private memberInfo id name signature : MemberModel =
        { Id = id; Name = name; Signature = signature; Parameters = []; ReturnType = "unit"; Summary = []; Remarks = []; Examples = []; Location = { File = ""; Line = 0 } }

    [<Fact>]
    let ``derive combines a companion type and module and derives objective facets`` () =
        let record = entity "Example.Order" "Order" EntityKind.Record [ memberInfo "Example.Order.Subtotal" "Subtotal" "decimal" ]
        let operations = entity "Example.OrderModule" "Order" EntityKind.Module [ memberInfo "Example.Order.tryCreate" "tryCreate" "decimal -> Order option" ]

        let organization = ApiOrganizationModel.derive [ record; operations ]
        let family = Assert.Single organization.Families

        Assert.Equal("Example.Order", family.Id)
        Assert.Equal<string list>([ "Example.Order"; "Example.OrderModule" ], family.EntityIds)
        let placement = family.Placements |> List.find (fun item -> item.SymbolId = "Example.Order.tryCreate")
        Assert.Contains(placement.Facets, fun facet -> facet.Dimension = "shape" && facet.Value = "option" && facet.Origin = CompilerDerived)

    [<Fact>]
    let ``API page directives order sections place members and inherit facets`` () =
        let create = memberInfo "Example.Order.create" "create" "decimal -> Order"
        let package : PackageModel =
            { Version = "1.0"; Entities = [ entity "Example.Order" "Order" EntityKind.Module [ create ] ]; Scenarios = []; Packages = []; Organization = ApiOrganizationModel.derive [ entity "Example.Order" "Order" EntityKind.Module [ create ] ] }
        let root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))
        let api = Path.Combine(root, "api")
        Directory.CreateDirectory(api) |> ignore
        File.WriteAllText(Path.Combine(api, "Example.Order.md"), "---\napi:\n  family: Example.Order\n  sections:\n    - id: construction\n      title: Construction\n      order: 10\n      members: [create]\n      facets:\n        task: [create]\n---\n# Order")

        let updated = ContentProvider.applyApiDocs root root package
        let family = Assert.Single updated.Organization.Families
        let placement = family.Placements |> List.find (fun item -> item.SymbolId = create.Id)

        Assert.Equal(Some "construction", placement.SectionId)
        Assert.Contains(placement.Facets, fun facet -> facet.Dimension = "task" && facet.Value = "create" && facet.Origin = SectionDefault)

    [<Fact>]
    let ``schema 4 artifacts migrate to deterministic API organization`` () =
        let json = """{"SchemaVersion":4,"Package":{"Version":"1.0","Entities":[{"Id":"Example.Order","Name":"Order","Kind":"Module","Summary":[],"Members":[],"Examples":[],"Entities":[]}],"Scenarios":[],"Packages":[]}}"""

        let artifact = History.readApiArtifact json

        Assert.Equal(History.ApiModelSchemaVersion, artifact.SchemaVersion)
        Assert.Equal("Example.Order", (Assert.Single artifact.Package.Organization.Families).Id)

    [<Theory>]
    [<InlineData("api-schema-3-package-namespaces.json")>]
    [<InlineData("api-schema-4-package-namespaces.json")>]
    let ``legacy capsule package ownership drops ancestor namespaces before history rendering`` fixtureName =
        let fixture = Path.Combine(AppContext.BaseDirectory, "Fixtures", fixtureName)
        let package = (History.readApiArtifact (File.ReadAllText fixture)).Package
        let packageInfo = Assert.Single package.Packages
        Assert.Equal<string list>([ "Example.Core" ], packageInfo.EntityIds)

        let releaseSet =
            { Id = "core"; Title = "Core"; Source = "docs"; Path = ""; Projects = []; IsDefault = true; Sidebar = true; Api = true
              ApiEntityIds = [ "Example"; "Example.Core" ]; FSharpPrelude = None }
        let site : SiteBuilder.DocsSetVersionSite =
            { Version = package.Version; Package = package; StaticRoot = None; UsesDocumentationSets = true
              Sets = [ { Set = releaseSet; Package = package; Pages = [] } ] }
        let output = Path.Combine(Path.GetTempPath(), "fsld-legacy-api-" + Guid.NewGuid().ToString("N"))
        SiteBuilder.buildDocsSetsHistory package.Version [ site ] SiteConfig.empty "light" output

        let packagePage = File.ReadAllText(Path.Combine(output, "api", "packages", "Core.html"))
        Assert.Contains("../Example.Core.html", packagePage)
        Assert.DoesNotContain("../Example.html", packagePage)

    [<Fact>]
    let ``sections appear in entity summaries sidebars and package landing pages`` () =
        let create = memberInfo "Example.Order.create" "create" "decimal -> Order"
        let order = entity "Example.Order" "Order" EntityKind.Module [ create ]
        let orderType = entity "Example.Order`1" "Order<'value>" EntityKind.Type []
        let family =
            { Id = order.Id
              Name = order.Name
              EntityIds = [ order.Id; orderType.Id ]
              Sections = [ { Id = "construction"; Title = "Construction"; Summary = []; Order = 10 } ]
              Placements = [ { SymbolId = create.Id; SectionId = Some "construction"; Facets = [] } ] }
        let package : PackageModel =
            { Version = "1.0"
              Entities = [ order; orderType ]
              Scenarios = []
              Packages = [ { Name = "Example"; EntityIds = [ order.Id; orderType.Id ]; Description = None } ]
              Organization =
                { Families = [ family ]
                  PackageSections = [ { PackageName = "Example"; Id = "domain"; Title = "Domain APIs"; Summary = []; Order = 10; EntityIds = [ order.Id; orderType.Id ] } ] } }
        let config = SiteConfig.empty
        let root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))
        let sourceOutput = Path.Combine(root, "source")
        let historyOutput = Path.Combine(root, "history-output")
        let docs = Path.Combine(root, "docs")
        Directory.CreateDirectory(docs) |> ignore

        SiteBuilder.build { Pages = []; Package = package; Config = config; Versions = []; Theme = "light"; RootPath = ""; SiteRootPath = ""; OutputDir = sourceOutput }
        SiteBuilder.buildHistory "1.0" [ "1.0", package, [], docs; "0.9", { package with Version = "0.9" }, [], docs ] config "light" historyOutput

        for output in [ sourceOutput; Path.Combine(historyOutput, "history", "0.9") ] do
            let entityHtml = File.ReadAllText(Path.Combine(output, "api", "Example.Order.html"))
            let packageHtml = File.ReadAllText(Path.Combine(output, "api", "packages", "Example.html"))
            let apiHtml = File.ReadAllText(Path.Combine(output, "api.html"))
            Assert.Contains("data-api-summary-section=\"construction\"", entityHtml)
            Assert.Contains("Example.Order.html#Example.Order-section-construction", entityHtml)
            Assert.Contains("Example.Order.html#Example.Order.create", entityHtml)
            Assert.Contains("data-api-package-section=\"domain\"", packageHtml)
            Assert.Contains(">Domain APIs<", packageHtml)
            Assert.DoesNotContain("../Example.Order`1.html", packageHtml)
            Assert.Contains("data-api-package-section=\"domain\"", apiHtml)
            Assert.DoesNotContain("api/Example.Order`1.html", apiHtml)

    [<Fact>]
    let ``sidebar lists a nested entity once when its package section also names it`` () =
        let child = entity "Example.Parent.Child" "Child" EntityKind.Module []
        let parent = { entity "Example.Parent" "Parent" EntityKind.Module [] with Entities = [ child ] }
        let package : PackageModel =
            { Version = "1.0"
              Entities = [ parent ]
              Scenarios = []
              Packages = [ { Name = "Example"; EntityIds = [ parent.Id; child.Id ]; Description = None } ]
              Organization =
                { Families = []
                  PackageSections =
                    [ { PackageName = "Example"
                        Id = "all"
                        Title = "All"
                        Summary = []
                        Order = 10
                        EntityIds = [ parent.Id; child.Id ] } ] } }

        let html = Giraffe.ViewEngine.RenderView.AsString.htmlNode (View.sidebar "" [] package)
        let occurrences = Regex.Matches(html, Regex.Escape("api/Example.Parent.Child.html")).Count

        Assert.Equal(1, occurrences)

    let private sidebarRoutes (html: string) =
        Regex.Matches(html, "href=\"[^\"]*api/([^\"#]+\.html)")
        |> Seq.cast<Match>
        |> Seq.map (fun item -> Uri.UnescapeDataString item.Groups.[1].Value)
        |> Seq.filter (fun route -> not (route.StartsWith("packages/", StringComparison.Ordinal)))
        |> Seq.toList

    let private sidebarPackage entities organization =
        let allEntities = Presentation.flattenEntities entities
        { Version = "1.0"
          Entities = entities
          Scenarios = []
          Packages = [ { Name = "Example"; EntityIds = allEntities |> List.map _.Id; Description = None } ]
          Organization = organization }

    let private sidebarSection entityIds =
        { PackageName = "Example"
          Id = "section"
          Title = "Section"
          Summary = []
          Order = 10
          EntityIds = entityIds }

    let private sidebarOrganization sections entities =
        { ApiOrganizationModel.derive entities with PackageSections = sections }

    let private renderSidebar entities organization =
        Giraffe.ViewEngine.RenderView.AsString.htmlNode (View.sidebar "" [] (sidebarPackage entities organization))

    [<Fact>]
    let ``sidebar retains parent and renders explicit child once`` () =
        let child = entity "Example.Parent.Child" "Child" EntityKind.Module []
        let parent = { entity "Example.Parent" "Parent" EntityKind.Module [] with Entities = [ child ] }
        let html = renderSidebar [ parent ] (sidebarOrganization [ sidebarSection [ parent.Id; child.Id ] ] [ parent ])
        let routes = sidebarRoutes html
        Assert.Equal(1, routes |> List.filter ((=) "Example.Parent.html") |> List.length)
        Assert.Equal(1, routes |> List.filter ((=) "Example.Parent.Child.html") |> List.length)

    [<Fact>]
    let ``sidebar keeps Foo and FooBar separate`` () =
        let foo = entity "Example.Foo" "Foo" EntityKind.Module []
        let fooBar = entity "Example.FooBar" "FooBar" EntityKind.Module []
        let html = renderSidebar [ foo; fooBar ] (sidebarOrganization [ sidebarSection [ foo.Id; fooBar.Id ] ] [ foo; fooBar ])
        let routes = sidebarRoutes html
        Assert.Equal(1, routes |> List.filter ((=) "Example.Foo.html") |> List.length)
        Assert.Equal(1, routes |> List.filter ((=) "Example.FooBar.html") |> List.length)

    [<Theory>]
    [<InlineData("type,module,child")>]
    [<InlineData("module,type,child")>]
    [<InlineData("child,type,module")>]
    let ``sidebar companion family preserves nested module child`` (order: string) =
        let nested = entity "Example.Flow.Nested" "Nested" EntityKind.Module []
        let operations =
            { entity "Example.FlowModule" "Flow" EntityKind.Module [] with Entities = [ nested ] }
        let flow = entity "Example.Flow" "Flow" EntityKind.Record []
        let entities = [ flow; operations ]
        let byName : Map<string, string> =
            Map.ofList [ "type", flow.Id; "module", operations.Id; "child", nested.Id ]
        let ids = order.Split(',') |> Array.toList |> List.map (fun key -> byName.[key])
        let html = renderSidebar entities (sidebarOrganization [ sidebarSection ids ] entities)
        let routes = sidebarRoutes html
        let familyRoute = if order.StartsWith("module", StringComparison.Ordinal) then "Example.FlowModule.html" else "Example.Flow.html"
        Assert.Equal(1, routes |> List.filter ((=) familyRoute) |> List.length)
        Assert.Equal(1, routes |> List.filter ((=) "Example.Flow.Nested.html") |> List.length)

    [<Fact>]
    let ``sidebar preserves unlisted companion descendant`` () =
        let nested = entity "Example.Flow.Nested" "Nested" EntityKind.Module []
        let operations =
            { entity "Example.FlowModule" "Flow" EntityKind.Module [] with Entities = [ nested ] }
        let flow = entity "Example.Flow" "Flow" EntityKind.Record []
        let entities = [ flow; operations ]
        let html = renderSidebar entities (sidebarOrganization [ sidebarSection [ flow.Id; operations.Id ] ] entities)
        let routes = sidebarRoutes html
        Assert.Equal(1, routes |> List.filter ((=) "Example.Flow.html") |> List.length)
        Assert.Equal(1, routes |> List.filter ((=) "Example.Flow.Nested.html") |> List.length)

    [<Fact>]
    let ``sidebar dotted ids without actual containment do not suppress entries`` () =
        let parent = entity "Example.A" "A" EntityKind.Module []
        let child = entity "Example.A.B" "A.B" EntityKind.Module []
        let html = renderSidebar [ parent; child ] (sidebarOrganization [ sidebarSection [ parent.Id; child.Id ] ] [ parent; child ])
        let routes = sidebarRoutes html
        Assert.Equal(1, routes |> List.filter ((=) "Example.A.html") |> List.length)
        Assert.Equal(1, routes |> List.filter ((=) "Example.A.B.html") |> List.length)

    [<Fact>]
    let ``sidebar repeated section assignments render family once`` () =
        let child = entity "Example.Parent.Child" "Child" EntityKind.Module []
        let parent = { entity "Example.Parent" "Parent" EntityKind.Module [] with Entities = [ child ] }
        let first = { sidebarSection [ parent.Id; child.Id; child.Id ] with Id = "first"; Title = "First"; Order = 10 }
        let second = { sidebarSection [ parent.Id; child.Id ] with Id = "second"; Title = "Second"; Order = 20 }
        let html = renderSidebar [ parent ] (sidebarOrganization [ first; second ] [ parent ])
        let routes = sidebarRoutes html
        Assert.Equal(1, routes |> List.filter ((=) "Example.Parent.html") |> List.length)
        Assert.Equal(1, routes |> List.filter ((=) "Example.Parent.Child.html") |> List.length)
        Assert.DoesNotContain(">Second<", html)

    let private sharedNamespaceFixture () =
        let aChild = entity "Shared.AChild" "AChild" EntityKind.Module []
        let aOperations =
            { entity "Shared.AOperations" "A" EntityKind.Module [] with Entities = [ aChild ] }
        let aType = entity "Shared.A" "A" EntityKind.Record []
        let bChild = entity "Shared.BChild" "BChild" EntityKind.Module []
        let bOperations =
            { entity "Shared.BOperations" "B" EntityKind.Module [] with Entities = [ bChild ] }
        let bType = entity "Shared.B" "B" EntityKind.Record []
        let root =
            { entity "Shared" "Shared" EntityKind.Namespace [] with
                Entities = [ aType; aOperations; bType; bOperations ] }
        let organization = ApiOrganizationModel.derive [ root ]
        let buildPackageModel (entities: EntityModel list) : PackageModel =
            { Version = "1.0"
              Entities = [ root ]
              Scenarios = []
              Packages =
                [ { Name = "Shared"
                    EntityIds = entities |> List.map _.Id
                    Description = None } ]
              Organization = organization }
        let aOwned : EntityModel list = [ aType; aOperations; aChild ]
        let bOwned : EntityModel list = [ bType; bOperations; bChild ]
        buildPackageModel aOwned, buildPackageModel bOwned

    [<Fact>]
    let ``sidebar package ownership remains isolated during family projection`` () =
        let packageA, packageB = sharedNamespaceFixture ()
        let routesA =
            Giraffe.ViewEngine.RenderView.AsString.htmlNode (View.sidebar "" [] packageA) |> sidebarRoutes
        let routesB =
            Giraffe.ViewEngine.RenderView.AsString.htmlNode (View.sidebar "" [] packageB) |> sidebarRoutes

        Assert.Contains("Shared.A.html", routesA)
        Assert.Contains("Shared.AChild.html", routesA)
        Assert.DoesNotContain("Shared.B.html", routesA)
        Assert.DoesNotContain("Shared.BChild.html", routesA)

        Assert.Contains("Shared.B.html", routesB)
        Assert.Contains("Shared.BChild.html", routesB)
        Assert.DoesNotContain("Shared.A.html", routesB)
        Assert.DoesNotContain("Shared.AChild.html", routesB)

    [<Fact>]
    let ``sidebar sets retain their own package entries`` () =
        let packageA, packageB = sharedNamespaceFixture ()
        let metadata title = ContentMetadata.empty title
        let page path title =
            { Metadata = metadata title
              ContentHtml = "<h1>" + title + "</h1>"
              Markdown = "# " + title
              FilePath = path + ".md"
              OutputPath = path + ".html"
              SectionOrder = 0 }
        let buildSite id title path package =
            { Set =
                { Id = id
                  Title = title
                  Source = "docs-" + id
                  Path = path
                  Projects = []
                  IsDefault = id = "a"
                  Sidebar = true
                  Api = true
                  ApiEntityIds = package.Packages |> List.collect _.EntityIds
                  FSharpPrelude = None }
              Package = package
              Pages = [ page (if path = "" then "index" else path + "/index") title ] }
        let output = Path.Combine(Path.GetTempPath(), "fslivedocs-set-ownership-" + Guid.NewGuid().ToString("N"))
        try
            let sites =
                [ buildSite "a" "Set A" "" packageA
                  buildSite "b" "Set B" "b" packageB ]
            SiteBuilder.buildDocsSets "1.0" sites SiteConfig.empty [ "1.0" ] "light" output
            let routesA = File.ReadAllText(Path.Combine(output, "index.html")) |> sidebarRoutes
            let routesB = File.ReadAllText(Path.Combine(output, "b", "index.html")) |> sidebarRoutes

            Assert.Contains("Shared.A.html", routesA)
            Assert.Contains("Shared.AChild.html", routesA)
            Assert.DoesNotContain("Shared.B.html", routesA)

            Assert.Contains("Shared.B.html", routesB)
            Assert.Contains("Shared.BChild.html", routesB)
            Assert.DoesNotContain("Shared.A.html", routesB)
        finally
            if Directory.Exists output then Directory.Delete(output, true)

    [<Fact>]
    let ``sidebar rejects cyclic projected family graphs`` () =
        let aTwo = entity "Example.A2" "A2" EntityKind.Module []
        let aThree = entity "Example.A3" "A3" EntityKind.Module []
        let bOne =
            { entity "Example.B1" "B1" EntityKind.Module [] with Entities = [ aTwo ] }
        let aOne =
            { entity "Example.A1" "A1" EntityKind.Module [] with Entities = [ bOne ] }
        let bTwo =
            { entity "Example.B2" "B2" EntityKind.Module [] with Entities = [ aThree ] }
        let family id entityIds =
            { Id = id
              Name = id
              EntityIds = entityIds
              Sections = []
              Placements = [] }
        let organization =
            { ApiOrganizationModel.empty with
                Families =
                    [ family "Example.A" [ "Example.A1"; "Example.A2"; "Example.A3" ]
                      family "Example.B" [ "Example.B1"; "Example.B2" ] ] }
        let package =
            { Version = "1.0"
              Entities = [ aOne; bTwo ]
              Scenarios = []
              Packages =
                [ { Name = "Example"
                    EntityIds = [ "Example.A1"; "Example.A2"; "Example.A3"; "Example.B1"; "Example.B2" ]
                    Description = None } ]
              Organization = organization }
        let error =
            Assert.Throws<InvalidOperationException>(fun () ->
                Giraffe.ViewEngine.RenderView.AsString.htmlNode (View.sidebar "" [] package) |> ignore)
        Assert.Contains("cycle", error.Message, StringComparison.OrdinalIgnoreCase)

    [<Fact>]
    let ``sidebar normalization preserves all reachable family ids`` () =
        let grandchild = entity "Example.Root.Child.Grandchild" "Grandchild" EntityKind.Module []
        let child = { entity "Example.Root.Child" "Child" EntityKind.Module [] with Entities = [ grandchild ] }
        let root = { entity "Example.Root" "Root" EntityKind.Module [] with Entities = [ child ] }
        let flat = entity "Example.Flat" "Flat" EntityKind.Module []
        let html = renderSidebar [ root; flat ] (sidebarOrganization [ sidebarSection [ root.Id; child.Id; grandchild.Id; flat.Id ] ] [ root; flat ])
        let routes = sidebarRoutes html
        let expected = [ "Example.Flat.html"; "Example.Root.Child.Grandchild.html"; "Example.Root.Child.html"; "Example.Root.html" ]
        Assert.Equal<string list>(expected, routes |> List.sort)
        Assert.All(expected, fun route -> Assert.Equal(1, routes |> List.filter ((=) route) |> List.length))

    [<Fact>]
    let ``Markdown synopsis uses the first non-empty paragraph rather than a heading`` () =
        let emptyParagraph = { Documentation.text "" with Kind = DocumentationNodeKind.Paragraph; Text = None }
        let laterParagraph = { emptyParagraph with Children = [ Documentation.text "Dequeue<'a> is a queue. More detail." ] }
        Assert.Equal("Dequeue<'a> is a queue.", Presentation.synopsis [ emptyParagraph; laterParagraph ])
        Assert.Equal("Dequeue<'a> is a queue.", Presentation.synopsis [ Documentation.markdown "# Dequeue\n\n`Dequeue<'a>` is a queue.\n\nMore detail." ])
        Assert.Equal("Lead paragraph.", Presentation.synopsis [ Documentation.markdown "Lead paragraph. {.lead}\n\nMore detail." ])

    [<Theory>]
    [<InlineData("```fsharp\nlet value = 1\n```", "let value = 1")>]
    [<InlineData("- first item\n- second item", "first item second item")>]
    [<InlineData("[Guide](https://example.com) for details.", "Guide for details.")>]
    [<InlineData("<strong>Important</strong> &lt;value&gt;.", "Important <value>.")>]
    let ``Markdown synopsis cleans non-paragraph blocks links and HTML`` markdown expected =
        Assert.Equal(expected, Presentation.synopsis [ Documentation.markdown markdown ])

    [<Fact>]
    let ``structured synopsis gives unlabelled symbol links a clean type name`` () =
        let symbol =
            { Kind = DocumentationNodeKind.SymbolReference; Text = None; Target = Some "T:Example.Fiber`2"; Language = None; Children = [] }
        let paragraph =
            { Documentation.text "" with
                Kind = DocumentationNodeKind.Paragraph
                Text = None
                Children = [ Documentation.text "Operations on a running "; symbol; Documentation.text "." ] }
        Assert.Equal("Operations on a running Fiber.", Presentation.synopsis [ paragraph ])
        Assert.Equal("Uses context safely.", Presentation.synopsis [ Documentation.text "Uses `context` safely." ])

    [<Fact>]
    let ``record companion families retain fields and organized module sections`` () =
        let field = memberInfo "Example.Customer.Name" "Name" "string"
        let create = memberInfo "Example.Customer.create" "create" "string -> Customer"
        let record = entity "Example.Customer" "Customer" EntityKind.Record [ field ]
        let companion = entity "Example.CustomerModule" "Customer" EntityKind.Module [ create ]
        let package : PackageModel =
            { Version = "1.0"; Entities = [ record; companion ]; Scenarios = []; Packages = []
              Organization = ApiOrganizationModel.derive [ record; companion ] }
        let output = Path.Combine(Path.GetTempPath(), "fsld-record-family-" + Guid.NewGuid().ToString("N"))
        SiteBuilder.build { Pages = []; Package = package; Config = SiteConfig.empty; Versions = []; Theme = "light"; RootPath = ""; SiteRootPath = ""; OutputDir = output }

        let page = File.ReadAllText(Path.Combine(output, "api", companion.Id + ".html"))
        Assert.Contains(">Record</span>", page)
        Assert.Contains("data-toc-title=\"Fields\"", page)
        Assert.Contains("href=\"#Example.Customer.Name\"", page)
        Assert.Contains("data-api-section=\"operations\"", page)
        Assert.Contains("id=\"Example.Customer.create\"", page)

    [<Fact>]
    let ``organized multi-package pages render in current and historical documentation sets`` () =
        let create =
            { memberInfo "Example.Flow.create" "create" "unit -> Flow" with
                Summary = [ { Kind = DocumentationNodeKind.SymbolReference; Text = None; Target = Some "Example.Layers.Scope"; Language = None; Children = [ Documentation.text "Scope" ] } ] }
        let flowType = entity "Example.Flow`1" "Flow<'a>" EntityKind.Union []
        let flowModule = { entity "Example.FlowModule" "Flow" EntityKind.Module [ create ] with Summary = [ Documentation.markdown "# Flow\n\nFlow builds `Work<'a>`.\n\nMore details." ] }
        let other = entity "Example.Layers.Scope" "Scope" EntityKind.Type []
        let root = { entity "Example" "Example" EntityKind.Namespace [] with Entities = [ flowType; flowModule; { entity "Example.Layers" "Layers" EntityKind.Namespace [] with Entities = [ other ] } ] }
        let organization = ApiOrganizationModel.derive [ root ]
        let directive : ApiOrganizationModel.FamilyDirective =
            { FamilyId = "Example.Flow"; Name = Some "Flow"; Sections = [ { Id = "construction"; Title = "Construction"; Summary = []; Order = 10; Symbols = [ create.Id ]; Members = []; Facets = [] } ]; PackageSections = [ { PackageName = "Core"; Id = "workflow"; Title = "Workflow APIs"; Summary = []; Order = 10; Entities = [ flowType.Id; flowModule.Id ] } ] }
        let model : PackageModel =
            { Version = "1.0"; Entities = [ root ]; Scenarios = []
              Packages = [ { Name = "Core"; EntityIds = [ flowType.Id; flowModule.Id ]; Description = None }; { Name = "Layers"; EntityIds = [ other.Id ]; Description = None } ]
              Organization = ApiOrganizationModel.applyDirective directive organization }
        let releaseSet =
            { Id = "core"; Title = "Core"; Source = "docs"; Path = ""; Projects = []; IsDefault = true; Sidebar = true; Api = true; ApiEntityIds = [ root.Id; flowType.Id; flowModule.Id; "Example.Layers"; other.Id ]; FSharpPrelude = None }
        let site : SiteBuilder.DocsSetVersionSite =
            { Version = "1.0"; Package = model; StaticRoot = None; UsesDocumentationSets = true
              Sets = [ { Set = releaseSet; Package = model; Pages = [] } ] }
        let output = Path.Combine(Path.GetTempPath(), "fsld-org-" + Guid.NewGuid().ToString("N"))
        SiteBuilder.buildDocsSetsHistory "1.0" [ site; { site with Version = "0.9" } ] SiteConfig.empty "light" output
        for prefix, expectedScopeHref in
            [ output, "href=\"../api/Example.Layers.Scope.html\""
              Path.Combine(output, "history", "0.9"), "href=\"../../../history/0.9/api/Example.Layers.Scope.html\"" ] do
            let api = Path.Combine(prefix, "api")
            let page = File.ReadAllText(Path.Combine(api, flowModule.Id + ".html"))
            let index = File.ReadAllText(Path.Combine(api, "index.html"))
            let core = File.ReadAllText(Path.Combine(api, "packages", "Core.html"))
            let layers = File.ReadAllText(Path.Combine(api, "packages", "Layers.html"))
            Assert.Contains("data-api-section=\"construction\"", page)
            Assert.Contains("data-api-summary-section=\"construction\"", page)
            Assert.Contains(expectedScopeHref, page)
            Assert.Equal(1, Regex.Matches(index, "data-api-family-card=\"Example.Flow\"").Count)
            Assert.Equal(1, Regex.Matches(core, "data-api-family-card=\"Example.Flow\"").Count)
            Assert.Contains("data-toc-title=\"Flow\"", page)
            Assert.Contains("data-api-package-section=\"workflow\"", index)
            Assert.Contains("data-api-package-section=\"workflow\"", core)
            Assert.DoesNotContain("data-toc-title=\"Flow\"><span class=\"leading-tight\">Flow</span><span class=\"badge badge-primary opacity-50 font-mono text-[10px]\">Module", page)
            Assert.Contains("Flow builds Work&lt;&#39;a&gt;.", index)
            Assert.DoesNotContain("# Flow", index)
            Assert.Contains("../Example.Layers.Scope.html", layers)
            Assert.DoesNotContain("../Example.FlowModule.html", layers)
            Assert.DoesNotContain("../Example.html", layers)
            let layersGroup = page.Substring(page.IndexOf(">Layers</a></summary>"))
            Assert.DoesNotContain("href=\"../api/Example.html\"", layersGroup)

    [<Fact>]
    let ``default organization merges a member placement that shares its entity ID`` () =
        let constructor = memberInfo "Example.Widget" ".ctor" "unit -> Widget"
        let widget = entity "Example.Widget" "Widget" EntityKind.Type [ constructor ]

        let family = ApiOrganizationModel.derive [ widget ] |> _.Families |> Assert.Single

        Assert.Single(family.Placements |> List.filter (fun placement -> placement.SymbolId = widget.Id)) |> ignore
