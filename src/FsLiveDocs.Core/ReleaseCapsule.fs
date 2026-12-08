namespace FsLiveDocs.Core

open System
open System.IO
open System.IO.Compression
open System.Security.Cryptography
open System.Text
open System.Net.Http
open System.Text.Json
open Reified
open FsLiveDocs.Core.Schema

/// Creates, validates, inspects, and extracts deterministic release capsules.
module ReleaseCapsule =

    [<Literal>]
    let ManifestSchemaVersion = 1

    /// Schema 7 adds an opt-in for full blog feed content.
    [<Literal>]
    let ContentSchemaVersion = 7

    /// Content schema versions this renderer reads. Older versions are migrated; unknown versions are rejected.
    let supportedContentSchemaVersions = set [ 1; 2; 3; 4; 5; 6; 7 ]

    [<Literal>]
    let HistoryIndexSchemaVersion = 1

    /// The renderer-neutral content artifact exactly as schema 1 persisted it, kept for migration only.
    module private LegacyContent =

        let private addSourceUrlDefaults (site: Nodes.JsonObject) =
            for name in [ "SourceUrlPattern"; "SourceBranch" ] do
                if not (site.ContainsKey name) then site[name] <- null

        /// Content schemas 1 and 2 predate blog metadata; fill every blog field with its default
        /// explicitly so the strict current codec can decode the page metadata.
        let private addBlogMetadataDefaults (metadata: Nodes.JsonObject) =
            let defaults: (string * Nodes.JsonNode) list =
                [ "Date", null
                  "Tags", Nodes.JsonArray()
                  "Category", null
                  "Draft", Nodes.JsonValue.Create(false)
                  "Summary", null
                  "Slug", null
                  "Series", null
                  "SeriesOrder", null
                  "Comments", Nodes.JsonValue.Create(false)
                  "BlogList", null ]
            for name, value in defaults do
                if not (metadata.ContainsKey name) then metadata[name] <- value

        let private decodeMigrated (root: Nodes.JsonObject) : ReleaseContentArtifact =
            match root["Site"] with
            | :? Nodes.JsonObject as site -> site["BlogFeedFullContent"] <- null
            | _ -> invalidOp "Content is missing Site."
            root["SchemaVersion"] <- Nodes.JsonValue.Create(ContentSchemaVersion)
            Json.deserialize (Json.compile ReleaseSchema.releaseContentArtifact) (root.ToJsonString())

        let migrateV6 (bytes: byte array) =
            Nodes.JsonNode.Parse(bytes) :?> Nodes.JsonObject |> decodeMigrated

        let private addExampleContextDefaults (root: Nodes.JsonObject) =
            match root["Site"] with
            | :? Nodes.JsonObject as site ->
                site["ExampleContext"] <- null
                site["ExampleStatusBadges"] <- null
            | _ -> invalidOp "Content is missing Site."
            match root["Pages"] with
            | :? Nodes.JsonArray as pages ->
                for page in pages do
                    match page["Metadata"] with
                    | :? Nodes.JsonObject as metadata -> metadata["ExampleContext"] <- null
                    | _ -> invalidOp "Content page is missing Metadata."
            | _ -> invalidOp "Content is missing Pages."

        let migrateV5 (bytes: byte array) : ReleaseContentArtifact =
            let root = Nodes.JsonNode.Parse(bytes) :?> Nodes.JsonObject
            match root["Site"] with
            | :? Nodes.JsonObject as site -> site["ExampleStatusBadges"] <- null
            | _ -> invalidOp "Content is missing Site."
            decodeMigrated root

        let migrateV4 (bytes: byte array) : ReleaseContentArtifact =
            let root =
                match Nodes.JsonNode.Parse(Encoding.UTF8.GetString bytes) with
                | :? Nodes.JsonObject as value -> value
                | _ -> invalidOp "Content schema 4 payload must be an object."
            addExampleContextDefaults root
            decodeMigrated root

        /// Schema 2 had documentation sets but predated blog metadata. Do not depend on
        /// Json.NET's treatment of absent record fields: write every default before current-schema decoding.
        let migrateV2 (bytes: byte array) : ReleaseContentArtifact =
            let root =
                match Nodes.JsonNode.Parse(Encoding.UTF8.GetString bytes) with
                | :? Nodes.JsonObject as value -> value
                | _ -> invalidOp "Content schema 2 payload must be an object."
            let schema = match root["SchemaVersion"] with | null -> 0 | value -> value.GetValue<int>()
            if schema <> 2 then invalidOp $"Content schema 2 payload declares schema {schema}."

            match root["Pages"] with
            | :? Nodes.JsonArray as pages ->
                for page in pages do
                    match page["Metadata"] with
                    | :? Nodes.JsonObject as metadata ->
                        addBlogMetadataDefaults metadata
                    | _ -> invalidOp "Content schema 2 page is missing Metadata."
            | _ -> invalidOp "Content schema 2 Pages must be an array."

            match root["Site"] with
            | :? Nodes.JsonObject as site ->
                site["CommentsProvider"] <- null
                addSourceUrlDefaults site
            | _ -> invalidOp "Content schema 2 is missing Site."
            addExampleContextDefaults root
            decodeMigrated root

        /// Schema 3 predates configurable source URLs. Add the absent fields explicitly before
        /// strict current-schema deserialization, preserving the legacy RepoUrl fallback.
        let migrateV3 (bytes: byte array) : ReleaseContentArtifact =
            let root =
                match Nodes.JsonNode.Parse(Encoding.UTF8.GetString bytes) with
                | :? Nodes.JsonObject as value -> value
                | _ -> invalidOp "Content schema 3 payload must be an object."
            let schema = match root["SchemaVersion"] with | null -> 0 | value -> value.GetValue<int>()
            if schema <> 3 then invalidOp $"Content schema 3 payload declares schema {schema}."
            match root["Site"] with
            | :? Nodes.JsonObject as site -> addSourceUrlDefaults site
            | _ -> invalidOp "Content schema 3 is missing Site."
            addExampleContextDefaults root
            decodeMigrated root

        [<CLIMutable>]
        type ContentPageV1 =
            { SourcePath: string
              Metadata: ContentMetadata
              Markdown: string }

        [<CLIMutable>]
        type ContentArtifactV1 =
            { SchemaVersion: int
              Pages: ContentPageV1 list
              Assets: ReleaseAsset list
              Site: SiteConfig }

        let private contentMetadataCodec = Json.compile SiteSchema.contentMetadata
        let private releaseAssetsCodec = Json.compile (Schema.listWith ReleaseSchema.releaseAsset)
        let private siteConfigCodec = Json.compile SiteSchema.siteConfig

        /// Case-insensitive lookup, matching the property-name tolerance the pre-Reified
        /// Newtonsoft-based reader had for this legacy format.
        let private required (objectValue: JsonElement) name =
            objectValue.EnumerateObject()
            |> Seq.tryFind (fun property -> property.NameEquals(name: string) || String.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            |> Option.map (fun property -> property.Value)
            |> Option.defaultWith (fun () -> invalidOp $"Content schema 1 is missing required field {name}.")

        let deserialize (bytes: byte array) =
            use document = JsonDocument.Parse(bytes)
            let root = document.RootElement

            let schema = (required root "SchemaVersion").GetInt32()

            if schema <> 1 then
                invalidOp $"Content schema 1 payload declares schema {schema}."

            let pages =
                match (required root "Pages").ValueKind with
                | JsonValueKind.Array ->
                    (required root "Pages").EnumerateArray()
                    |> Seq.map (fun page ->
                        { SourcePath = (required page "SourcePath").GetString()
                          Metadata =
                            match Nodes.JsonNode.Parse((required page "Metadata").GetRawText()) with
                            | :? Nodes.JsonObject as metadata ->
                                addBlogMetadataDefaults metadata
                                metadata["ExampleContext"] <- null
                                Json.deserialize contentMetadataCodec (metadata.ToJsonString())
                            | _ -> invalidOp "Content schema 1 page Metadata must be an object."
                          Markdown = (required page "Markdown").GetString() })
                    |> Seq.toList
                | _ -> invalidOp "Content schema 1 Pages must be an array."

            let assets = Json.deserialize releaseAssetsCodec ((required root "Assets").GetRawText())
            let siteNode =
                match Nodes.JsonNode.Parse((required root "Site").GetRawText()) with
                | :? Nodes.JsonObject as value ->
                    addSourceUrlDefaults value
                    value["ExampleContext"] <- null
                    value["ExampleStatusBadges"] <- null
                    value["BlogFeedFullContent"] <- null
                    value
                | _ -> invalidOp "Content schema 1 Site must be an object."
            let site = Json.deserialize siteConfigCodec (siteNode.ToJsonString())

            { SchemaVersion = schema
              Pages = pages
              Assets = assets
              Site = site }

        /// Deterministically lifts a schema-1 content artifact to schema 2: one implicit default
        /// set rooted at the site, owning every page and the whole API surface.
        let migrate
            (semanticPrelude: string)
            (api: ApiModelArtifact)
            (legacy: ContentArtifactV1)
            : ReleaseContentArtifact =
            let rec entityIds (entities: EntityModel list) =
                entities |> List.collect (fun entity -> entity.Id :: entityIds entity.Entities)

            let defaultSet: ReleaseDocsSet =
                { Id = DocsSet.DefaultId
                  Title =
                    legacy.Site.SiteName
                    |> Option.filter (System.String.IsNullOrWhiteSpace >> not)
                    |> Option.defaultValue "Documentation"
                  Source = "docs"
                  Path = ""
                  Projects =
                    (if isNull (box api.Package.Packages) then
                         []
                     else
                         api.Package.Packages)
                    |> List.map _.Name
                  IsDefault = true
                  Sidebar = true
                  Api = true
                  ApiEntityIds = entityIds api.Package.Entities
                  FSharpPrelude =
                    if System.String.IsNullOrWhiteSpace semanticPrelude then
                        None
                    else
                        Some semanticPrelude }

            { SchemaVersion = ContentSchemaVersion
              UsesDocumentationSets = false
              Pages =
                legacy.Pages
                |> List.map (fun page ->
                    { SourcePath = page.SourcePath
                      SetId = DocsSet.DefaultId
                      Metadata =
                        { page.Metadata with
                            Date = None
                            Tags = []
                            Category = None
                            Draft = false
                            Summary = None
                            Slug = None
                            Series = None
                            SeriesOrder = None
                            Comments = false
                            BlogList = None }
                      Markdown = page.Markdown })
              Assets = legacy.Assets
              Site = legacy.Site
              DocsSets = [ defaultSet ] }

    let private archiveTimestamp = DateTimeOffset(1980, 1, 1, 0, 0, 0, TimeSpan.Zero)
    let private maximumEntryCount = 10_000
    let private maximumEntrySize = 64L * 1024L * 1024L
    let private maximumTotalSize = 256L * 1024L * 1024L

    let private sha256Bytes (bytes: byte array) =
        bytes |> SHA256.HashData |> Convert.ToHexString |> _.ToLowerInvariant()

    // Every persisted release-artifact type is serialized through a Reified.Schema codec compiled
    // from `FsLiveDocs.Core.Schema`, wire-compatible with the
    // pre-Reified format (see `DocumentationSchema` for the shared compatibility rules).
    let private apiCodec = Json.compile ApiSchema.apiModelArtifact
    let private semanticCodec = Json.compile SemanticSchema.semanticDocumentationArtifact
    let private contentCodec = Json.compile ReleaseSchema.releaseContentArtifact
    let private manifestCodec = Json.compile ReleaseSchema.releaseCapsuleManifest
    let private historyIndexCodec = Json.compile ReleaseSchema.releaseHistoryIndex

    let private serializeWith codec value =
        Json.serializeBytes codec value

    let private deserializeWith codec (bytes: byte array) =
        Json.deserializeBytes codec bytes

    let private normalizedEntryPath (path: string) =
        let normalized = path.Replace('\\', '/').TrimStart('/')
        if String.IsNullOrWhiteSpace normalized
           || Path.IsPathRooted path
           || normalized.Split('/') |> Array.exists (fun segment -> segment = ".." || segment = ".") then
            invalidOp $"Unsafe release capsule path: {path}"
        normalized

    let private createComponent schemaVersion path (bytes: byte array) : ReleaseComponent =
        {
            SchemaVersion = schemaVersion
            Path = path
            Sha256 = sha256Bytes bytes
            Size = int64 bytes.LongLength
        }

    let private mediaType (path: string) =
        match Path.GetExtension(path).ToLowerInvariant() with
        | ".css" -> "text/css"
        | ".js" -> "text/javascript"
        | ".json" -> "application/json"
        | ".svg" -> "image/svg+xml"
        | ".png" -> "image/png"
        | ".jpg" | ".jpeg" -> "image/jpeg"
        | ".gif" -> "image/gif"
        | ".webp" -> "image/webp"
        | ".ico" -> "image/x-icon"
        | ".woff" -> "font/woff"
        | ".woff2" -> "font/woff2"
        | ".txt" -> "text/plain"
        | _ -> "application/octet-stream"

    let private writeEntry (archive: ZipArchive) path bytes =
        let entry = archive.CreateEntry(normalizedEntryPath path, CompressionLevel.Optimal)
        entry.LastWriteTime <- archiveTimestamp
        entry.ExternalAttributes <- 0
        use stream = entry.Open()
        stream.Write(bytes, 0, bytes.Length)

    let private captureCounts (api: ApiModelArtifact) (semantic: SemanticDocumentationArtifact) (content: ReleaseContentArtifact) =
        let rec countEntities (entities: EntityModel list) : int * int * int =
            entities
            |> List.fold (fun (entityCount, memberCount, exampleCount) (entity: EntityModel) ->
                let nestedEntities, nestedMembers, nestedExamples = countEntities entity.Entities
                entityCount + nestedEntities + 1,
                memberCount + nestedMembers + entity.Members.Length,
                exampleCount + nestedExamples + entity.Examples.Length + (entity.Members |> List.sumBy (fun member' -> member'.Examples.Length))) (0, 0, 0)
        let entities, members, examples = countEntities api.Package.Entities
        let rec countNodes nodes = nodes |> List.sumBy (fun node -> 1 + countNodes node.Children)
        let documentationNodes =
            let rec inEntities (entities: EntityModel list) =
                entities
                |> List.sumBy (fun (entity: EntityModel) ->
                    countNodes entity.Summary
                    + (entity.Members |> List.sumBy (fun (member': MemberModel) -> countNodes member'.Summary + countNodes member'.Remarks))
                    + inEntities entity.Entities)
            inEntities api.Package.Entities
        let blocks = semantic.Pages |> List.collect _.Blocks
        {
            Entities = entities
            Members = members
            Examples = examples
            DocumentationNodes = documentationNodes
            Pages = content.Pages.Length
            CodeBlocks = blocks.Length
            Tooltips = blocks |> List.sumBy _.Tooltips.Length
            Diagnostics = blocks |> List.sumBy _.Diagnostics.Length
            Assets = content.Assets.Length
        }

    let private validateApi (api: ApiModelArtifact) =
        if String.IsNullOrWhiteSpace api.Package.Version then invalidOp "Release API artifact has no product version."

        let entityIds = Collections.Generic.HashSet<string>(StringComparer.Ordinal)
        let memberIds = Collections.Generic.HashSet<string>(StringComparer.Ordinal)

        let addId kind (ids: Collections.Generic.HashSet<string>) id =
            if String.IsNullOrWhiteSpace id then
                invalidOp "Release API artifact contains an empty symbol ID."
            if not (ids.Add id) then
                invalidOp $"Release API artifact contains duplicate {kind} ID {id}."

        let rec validateEntities (entities: EntityModel list) =
            for entity in entities do
                addId "entity" entityIds entity.Id
                for member' in entity.Members do
                    addId "member" memberIds member'.Id
                validateEntities entity.Entities

        validateEntities api.Package.Entities

        let allSymbolIds = Set.union (entityIds |> Set.ofSeq) (memberIds |> Set.ofSeq)
        match api.Package.Organization.Families |> List.countBy _.Id |> List.tryFind (fun (_, count) -> count > 1) with
        | Some(id, _) -> invalidOp $"Release API organization contains duplicate family ID {id}."
        | None -> ()
        for family in api.Package.Organization.Families do
            if String.IsNullOrWhiteSpace family.Id then invalidOp "Release API organization contains a family without an ID."
            if String.IsNullOrWhiteSpace family.Name then invalidOp $"API family {family.Id} has no display name."
            match family.Sections |> List.countBy _.Id |> List.tryFind (fun (_, count) -> count > 1) with
            | Some(id, _) -> invalidOp $"API family {family.Id} contains duplicate section ID {id}."
            | None -> ()
            for sectionInfo in family.Sections do
                if String.IsNullOrWhiteSpace sectionInfo.Id then invalidOp $"API family {family.Id} contains a section without an ID."
                if String.IsNullOrWhiteSpace sectionInfo.Title then invalidOp $"API family {family.Id} section {sectionInfo.Id} has no title."
            let sectionIds = family.Sections |> List.map _.Id |> Set.ofList
            for entityId in family.EntityIds do
                if not (entityIds.Contains entityId) then invalidOp $"API family {family.Id} contains unknown entity {entityId}."
            match family.Placements |> List.countBy _.SymbolId |> List.tryFind (fun (_, count) -> count > 1) with
            | Some(id, _) -> invalidOp $"API family {family.Id} places symbol {id} more than once."
            | None -> ()
            for placement in family.Placements do
                if not (allSymbolIds.Contains placement.SymbolId) then invalidOp $"API family {family.Id} places unknown symbol {placement.SymbolId}."
                match placement.SectionId with
                | Some id when not (sectionIds.Contains id) -> invalidOp $"API family {family.Id} places {placement.SymbolId} in unknown section {id}."
                | _ -> ()
                for facet in placement.Facets do
                    if String.IsNullOrWhiteSpace facet.Dimension || String.IsNullOrWhiteSpace facet.Value then
                        invalidOp $"API symbol {placement.SymbolId} contains an empty facet dimension or value."

        let packageNames = api.Package.Packages |> List.map _.Name |> Set.ofList
        match api.Package.Organization.PackageSections |> List.countBy (fun sectionInfo -> sectionInfo.PackageName, sectionInfo.Id) |> List.tryFind (fun (_, count) -> count > 1) with
        | Some((packageName, id), _) -> invalidOp $"Package {packageName} contains duplicate API section ID {id}."
        | None -> ()
        for sectionInfo in api.Package.Organization.PackageSections do
            if not (packageNames.Contains sectionInfo.PackageName) then invalidOp $"API package section {sectionInfo.Id} references unknown package {sectionInfo.PackageName}."
            if String.IsNullOrWhiteSpace sectionInfo.Id then invalidOp $"Package {sectionInfo.PackageName} contains an API section without an ID."
            if String.IsNullOrWhiteSpace sectionInfo.Title then invalidOp $"API package section {sectionInfo.PackageName}/{sectionInfo.Id} has no title."
            for entityId in sectionInfo.EntityIds do
                if not (entityIds.Contains entityId) then invalidOp $"API package section {sectionInfo.PackageName}/{sectionInfo.Id} references unknown entity {entityId}."

    let private validateSemantic (semantic: SemanticDocumentationArtifact) =
        match semantic.Pages |> List.countBy _.SourcePath |> List.tryFind (fun (_, count) -> count > 1) with
        | Some (path, _) -> invalidOp $"Release semantic artifact contains duplicate page {path}."
        | None -> ()
        let blocks = semantic.Pages |> List.collect _.Blocks
        match blocks |> List.countBy _.Id |> List.tryFind (fun (_, count) -> count > 1) with
        | Some (id, _) -> invalidOp $"Release semantic artifact contains duplicate block ID {id}."
        | None -> ()
        for block in blocks do
            if String.IsNullOrWhiteSpace block.Id || String.IsNullOrWhiteSpace block.SourceHash || String.IsNullOrWhiteSpace block.ContextHash then
                invalidOp "Release semantic artifact contains a block without an ID, source hash, or context hash."
            for token in block.Lines |> List.collect _.Tokens do
                match token.Tooltip with
                | Some index when index < 0 || index >= block.Tooltips.Length ->
                    invalidOp $"Release semantic block {block.Id} contains invalid tooltip index {index}."
                | _ -> ()

    let private validateDocsSets (content: ReleaseContentArtifact) =
        let sets = content.DocsSets

        if sets.IsEmpty then
            invalidOp "Release content artifact declares no documentation sets."

        if not content.UsesDocumentationSets && sets.Length <> 1 then
            invalidOp "A legacy-layout release content artifact must declare exactly one implicit documentation set."

        match sets |> List.countBy _.Id |> List.tryFind (fun (_, count) -> count > 1) with
        | Some(id, _) -> invalidOp $"Release content artifact contains duplicate documentation set id {id}."
        | None -> ()

        match sets |> List.countBy _.Path |> List.tryFind (fun (_, count) -> count > 1) with
        | Some(path, _) ->
            let label = if path = "" then "the site root" else path
            invalidOp $"Two captured documentation sets resolve to {label}."
        | None -> ()

        match sets |> List.filter _.IsDefault with
        | [ _ ] -> ()
        | other ->
            invalidOp
                $"Release content artifact must declare exactly one default documentation set; found {other.Length}."

        for set in sets do
            if String.IsNullOrWhiteSpace set.Id then
                invalidOp "Release content artifact contains a documentation set without an id."

            normalizedEntryPath set.Source |> ignore

            if not set.IsDefault && String.IsNullOrWhiteSpace set.Path then
                invalidOp $"Non-default documentation set {set.Id} has no route."

            if not (String.IsNullOrWhiteSpace set.Path) then
                normalizedEntryPath set.Path |> ignore

            match
                set.ApiEntityIds
                |> List.countBy id
                |> List.tryFind (fun (_, count) -> count > 1)
            with
            | Some(id, _) -> invalidOp $"Documentation set {set.Id} contains duplicate API entity id {id}."
            | None -> ()

        let knownSetIds = sets |> List.map _.Id |> Set.ofList

        match
            content.Pages
            |> List.tryFind (fun page -> not (knownSetIds.Contains page.SetId))
        with
        | Some page -> invalidOp $"Release page {page.SourcePath} belongs to unknown documentation set {page.SetId}."
        | None -> ()

        let prefixes =
            sets
            |> List.map (fun set -> set.Id, (if set.Path = "" then "" else set.Path.Trim('/') + "/"))
            |> Map.ofList

        match
            content.Pages
            |> List.countBy (fun page -> prefixes.[page.SetId] + page.SourcePath)
            |> List.tryFind (fun (_, count) -> count > 1)
        with
        | Some(path, _) -> invalidOp $"Captured documentation pages collide when materialized at {path}."
        | None -> ()

    let private validateContent (content: ReleaseContentArtifact) =
        validateDocsSets content
        // Set identity is part of a page's key: two sets may each legitimately own an "index.md".
        match
            content.Pages
            |> List.countBy (fun page -> page.SetId, page.SourcePath)
            |> List.tryFind (fun (_, count) -> count > 1)
        with
        | Some((setId, path), _) -> invalidOp $"Release content artifact contains duplicate page {path} in set {setId}."
        | None -> ()
        content.Pages |> List.iter (fun page -> normalizedEntryPath page.SourcePath |> ignore)
        match content.Assets |> List.countBy _.Path |> List.tryFind (fun (_, count) -> count > 1) with
        | Some (path, _) -> invalidOp $"Release content artifact contains duplicate asset {path}."
        | None -> ()
        for asset in content.Assets do
            normalizedEntryPath asset.Path |> ignore
            if String.IsNullOrWhiteSpace asset.MediaType then invalidOp $"Release asset {asset.Path} has no media type."

    let private createCore
        usesDocumentationSets
        path
        sourceRevision
        captureToolVersion
        (api: ApiModelArtifact)
        (semantic: SemanticDocumentationArtifact)
        site
        (docsSets: ReleaseDocsSet list)
        pages
        assets
        =
        let fullPath = Path.GetFullPath path
        if File.Exists fullPath then invalidOp $"Release capsule already exists: {fullPath}"
        let directory = Path.GetDirectoryName fullPath
        if not (String.IsNullOrWhiteSpace directory) then Directory.CreateDirectory directory |> ignore

        let normalizedAssets =
            assets
            |> List.map (fun (path, bytes: byte array) -> normalizedEntryPath path, bytes)
            |> List.sortBy fst
        let duplicates = normalizedAssets |> List.countBy fst |> List.filter (fun (_, count) -> count > 1)
        if not duplicates.IsEmpty then invalidOp $"Release content contains duplicate asset path: {fst duplicates.Head}"

        // Validate plain model values before a strict codec attempts to write them, so malformed
        // authored organization reports its field rather than failing inside the JSON encoder.
        validateApi api
        let apiBytes = serializeWith apiCodec api
        let semanticBytes = serializeWith semanticCodec semantic

        let content: ReleaseContentArtifact =
            { SchemaVersion = ContentSchemaVersion
              UsesDocumentationSets = usesDocumentationSets
              Pages = pages |> List.sortBy (fun page -> page.SetId, page.SourcePath)
              Assets =
                normalizedAssets
                |> List.map (fun (path, bytes) ->
                    { Path = path
                      MediaType = mediaType path
                      Sha256 = sha256Bytes bytes
                      Size = int64 bytes.LongLength })
              // Comment embeds are live site configuration, not historical content meaning.
              // A capsule must remain renderer-neutral and cannot archive third-party JS config.
              Site = { site with CommentsProvider = None }
              // Configuration order drives the set switcher and is itself deterministic input.
              DocsSets = docsSets }

        validateApi api
        validateSemantic semantic
        validateContent content
        let contentBytes = serializeWith contentCodec content
        let manifest =
            {
                SchemaVersion = ManifestSchemaVersion
                ProductVersion = api.Package.Version
                SourceRevision = sourceRevision
                CaptureToolVersion = captureToolVersion
                Api = createComponent api.SchemaVersion "api.json" apiBytes
                Semantic = createComponent semantic.SchemaVersion "semantic.json" semanticBytes
                Content = createComponent content.SchemaVersion "content.json" contentBytes
            }
        let manifestBytes = serializeWith manifestCodec manifest

        use file = File.Create fullPath
        use archive = new ZipArchive(file, ZipArchiveMode.Create)
        [ "api.json", apiBytes
          "content.json", contentBytes
          "manifest.json", manifestBytes
          "semantic.json", semanticBytes ]
        |> List.iter (fun (entryPath, bytes) -> writeEntry archive entryPath bytes)
        normalizedAssets
        |> List.iter (fun (assetPath, bytes) -> writeEntry archive ("assets/" + assetPath) bytes)
        archive.Dispose()
        file.Dispose()

        {
            Path = fullPath
            Sha256 = History.sha256 fullPath
            CompressedSize = FileInfo(fullPath).Length
            UncompressedSize = int64 manifestBytes.LongLength + manifest.Api.Size + manifest.Semantic.Size + manifest.Content.Size + (content.Assets |> List.sumBy _.Size)
            Manifest = manifest
            Counts = captureCounts api semantic content
        }

    /// Creates a complete multi-set capsule without overwriting an existing release.
    let createWithDocsSets path sourceRevision captureToolVersion api semantic site docsSets pages assets =
        createCore true path sourceRevision captureToolVersion api semantic site docsSets pages assets

    /// Creates a complete legacy single-set capsule. Kept source-compatible for callers that
    /// predate documentation sets; new capture code should call <see cref="createWithDocsSets"/>.
    let create
        path
        sourceRevision
        captureToolVersion
        (api: ApiModelArtifact)
        (semantic: SemanticDocumentationArtifact)
        site
        pages
        assets
        =
        let rec entityIds (entities: EntityModel list) =
            entities
            |> List.collect (fun (entity: EntityModel) -> entity.Id :: entityIds entity.Entities)

        let implicitSet: ReleaseDocsSet =
            { Id = DocsSet.DefaultId
              Title =
                site.SiteName
                |> Option.filter (String.IsNullOrWhiteSpace >> not)
                |> Option.defaultValue "Documentation"
              Source = "docs"
              Path = ""
              Projects =
                (if isNull (box api.Package.Packages) then
                     []
                 else
                     api.Package.Packages)
                |> List.map _.Name
              IsDefault = true
              Sidebar = true
              Api = true
              ApiEntityIds = entityIds api.Package.Entities
              FSharpPrelude =
                if String.IsNullOrWhiteSpace semantic.Prelude then
                    None
                else
                    Some semantic.Prelude }

        let identifiedPages =
            pages
            |> List.map (fun (page: ReleaseContentPage) ->
                if String.IsNullOrWhiteSpace page.SetId then
                    { page with SetId = DocsSet.DefaultId }
                else
                    page)

        createCore false path sourceRevision captureToolVersion api semantic site [ implicitSet ] identifiedPages assets

    let private readEntries path =
        use archive = ZipFile.OpenRead path
        let entries = archive.Entries |> Seq.toList
        if entries.Length > maximumEntryCount then
            invalidOp $"Release capsule has {entries.Length} entries; the limit is {maximumEntryCount}."
        let duplicates = entries |> List.countBy _.FullName |> List.filter (fun (_, count) -> count > 1)
        if not duplicates.IsEmpty then invalidOp $"Release capsule contains duplicate entry: {fst duplicates.Head}"
        let mutable totalSize = 0L
        entries
        |> List.map (fun entry ->
            let name = normalizedEntryPath entry.FullName
            if name.EndsWith("/", StringComparison.Ordinal) then invalidOp $"Release capsule contains a directory entry: {name}"
            let unixFileType = (entry.ExternalAttributes >>> 16) &&& 0xF000
            if unixFileType = 0xA000 then invalidOp $"Release capsule contains a symbolic link: {name}"
            if entry.Length < 0L || entry.Length > maximumEntrySize then
                invalidOp $"Release capsule entry {name} is larger than the {maximumEntrySize} byte limit."
            totalSize <- totalSize + entry.Length
            if totalSize > maximumTotalSize then
                invalidOp $"Release capsule expands beyond the {maximumTotalSize} byte limit."
            use stream = entry.Open()
            use memory = new MemoryStream(int entry.Length)
            stream.CopyTo memory
            if memory.Length <> entry.Length then invalidOp $"Release capsule entry size changed while reading: {name}"
            name, memory.ToArray())
        |> Map.ofList

    let private required (name: string) (entries: Map<string, byte array>) =
        entries |> Map.tryFind name |> Option.defaultWith (fun () -> invalidOp $"Release capsule is missing {name}.")

    let private verifyComponent (releaseComponent: ReleaseComponent) entries =
        let bytes = required releaseComponent.Path entries
        if int64 bytes.LongLength <> releaseComponent.Size then invalidOp $"Release component size mismatch: {releaseComponent.Path}"
        let actual = sha256Bytes bytes
        if not (actual.Equals(releaseComponent.Sha256, StringComparison.OrdinalIgnoreCase)) then
            invalidOp $"Release component checksum mismatch: {releaseComponent.Path}"
        bytes

    /// Verifies a capsule and returns its manifest and component models.
    let load path =
        let fullPath = Path.GetFullPath path
        if not (File.Exists fullPath) then invalidOp $"Release capsule is missing: {fullPath}"
        let entries = readEntries fullPath
        let manifest = required "manifest.json" entries |> deserializeWith manifestCodec
        if manifest.SchemaVersion <> ManifestSchemaVersion then
            invalidOp $"Unsupported release capsule manifest schema {manifest.SchemaVersion}; expected {ManifestSchemaVersion}."
        let api = verifyComponent manifest.Api entries |> Encoding.UTF8.GetString |> History.readApiArtifact

        let semantic =
            verifyComponent manifest.Semantic entries
            |> System.Text.Encoding.UTF8.GetString
            |> History.readSemanticArtifact

        let contentBytes = verifyComponent manifest.Content entries
        // The manifest records the exact persisted content contract. Deserialize against that
        // version's shape, then migrate supported older versions with a small deterministic step.
        let content =
            match manifest.Content.SchemaVersion with
            | ContentSchemaVersion -> deserializeWith contentCodec contentBytes
            | 5 -> LegacyContent.migrateV5 contentBytes
            | 6 -> LegacyContent.migrateV6 contentBytes
            | 4 -> LegacyContent.migrateV4 contentBytes
            | 3 -> LegacyContent.migrateV3 contentBytes
            | 2 -> LegacyContent.migrateV2 contentBytes
            | 1 -> LegacyContent.migrate semantic.Prelude api (LegacyContent.deserialize contentBytes)
            | other ->
                let supported =
                    supportedContentSchemaVersions
                    |> Set.toList
                    |> List.map string
                    |> String.concat ", "

                invalidOp $"Unsupported content schema {other}; supported versions are {supported}."

        if api.SchemaVersion <> History.ApiModelSchemaVersion then
            invalidOp $"Unsupported API model schema {api.SchemaVersion}; expected {History.ApiModelSchemaVersion}."

        if manifest.Semantic.SchemaVersion <> 2 && manifest.Semantic.SchemaVersion <> History.SemanticSchemaVersion then
            invalidOp $"Unsupported semantic schema {manifest.Semantic.SchemaVersion}."
        if semantic.SchemaVersion <> History.SemanticSchemaVersion then
            invalidOp $"Unsupported semantic schema {semantic.SchemaVersion}; expected {History.SemanticSchemaVersion}."

        if not (supportedContentSchemaVersions.Contains manifest.Content.SchemaVersion) then
            invalidOp $"Unsupported content schema {manifest.Content.SchemaVersion}."

        if content.SchemaVersion <> ContentSchemaVersion then
            invalidOp $"Content schema migration produced {content.SchemaVersion}; expected {ContentSchemaVersion}."

        let knownEntities =
            let rec ids entities =
                entities
                |> List.collect (fun (entity: EntityModel) -> entity.Id :: ids entity.Entities)

            ids api.Package.Entities |> Set.ofList

        match
            content.DocsSets
            |> List.collect _.ApiEntityIds
            |> List.tryFind (knownEntities.Contains >> not)
        with
        | Some id -> invalidOp $"Release documentation set exposes unknown API entity {id}."
        | None -> ()

        validateApi api
        validateSemantic semantic
        validateContent content
        if api.Package.Version <> manifest.ProductVersion then invalidOp "Release capsule product version does not match its API artifact."
        for asset in content.Assets do
            let bytes = required ("assets/" + normalizedEntryPath asset.Path) entries
            if int64 bytes.LongLength <> asset.Size || sha256Bytes bytes <> asset.Sha256 then
                invalidOp $"Release asset integrity mismatch: {asset.Path}"
        let expectedEntries =
            [ "manifest.json"; manifest.Api.Path; manifest.Semantic.Path; manifest.Content.Path ]
            @ (content.Assets |> List.map (fun asset -> "assets/" + normalizedEntryPath asset.Path))
            |> Set.ofList
        let unexpected = entries |> Map.toSeq |> Seq.map fst |> Seq.filter (expectedEntries.Contains >> not) |> Seq.tryHead
        match unexpected with
        | Some name -> invalidOp $"Release capsule contains undeclared entry: {name}"
        | None -> ()
        manifest, api, semantic, content, entries

    /// Inspects and fully verifies a capsule without extracting it.
    let inspect path =
        let manifest, api, semantic, content, entries = load path
        let fullPath = Path.GetFullPath path
        {
            Path = fullPath
            Sha256 = History.sha256 fullPath
            CompressedSize = FileInfo(fullPath).Length
            UncompressedSize = entries |> Map.toSeq |> Seq.sumBy (fun (_, bytes) -> int64 bytes.LongLength)
            Manifest = manifest
            Counts = captureCounts api semantic content
        }

    /// Markdown frontmatter for materialized pages: camelCase, omitting absent fields -- a
    /// human/tool-facing rendering, not part of the capsule wire format `ContentMetadata` itself
    /// is schema-pinned to, so it is built directly rather than through a Reified codec.
    let private frontMatterJson (metadata: ContentMetadata) =
        let node = Nodes.JsonObject()
        node["title"] <- Nodes.JsonValue.Create metadata.Title
        metadata.Type |> Option.iter (fun value -> node["type"] <- Nodes.JsonValue.Create value)
        metadata.Project |> Option.iter (fun value -> node["project"] <- Nodes.JsonValue.Create value)
        metadata.TargetFramework |> Option.iter (fun value -> node["targetFramework"] <- Nodes.JsonValue.Create value)
        metadata.Platform |> Option.iter (fun value -> node["platform"] <- Nodes.JsonValue.Create value)
        node.ToJsonString(JsonSerializerOptions(WriteIndented = true))

    /// Materializes renderer-neutral content under a validated destination.
    /// Pages and assets are laid out under each set's route prefix, so a history render can scan
    /// one tree and recover the same source paths the semantic artifact was keyed by.
    let materializeContentWithSets path destination =
        let _, api, semantic, content, entries = load path
        let root = Path.GetFullPath destination
        Directory.CreateDirectory root |> ignore

        let routePrefixById =
            content.DocsSets
            |> List.map (fun set -> set.Id, (if set.Path = "" then "" else set.Path.Trim('/') + "/"))
            |> Map.ofList

        let safeCombine (relative: string) =
            let output = Path.GetFullPath(Path.Combine(root, relative))

            if
                output <> root
                && not (output.StartsWith(root + string Path.DirectorySeparatorChar, StringComparison.Ordinal))
            then
                invalidOp $"Unsafe release path: {relative}"

            output

        for page in content.Pages do
            let sourceRelative = normalizedEntryPath page.SourcePath

            if not (sourceRelative.EndsWith(".md", StringComparison.OrdinalIgnoreCase)) then
                invalidOp $"Release page is not Markdown: {sourceRelative}"

            let routePrefix =
                routePrefixById |> Map.tryFind page.SetId |> Option.defaultValue ""

            let output = safeCombine (routePrefix + sourceRelative)
            Directory.CreateDirectory(Path.GetDirectoryName output) |> ignore
            let frontMatter = frontMatterJson page.Metadata
            File.WriteAllText(output, "---\n" + frontMatter + "\n---\n" + page.Markdown)
        for asset in content.Assets do
            let relative = normalizedEntryPath asset.Path
            let output = safeCombine relative
            Directory.CreateDirectory(Path.GetDirectoryName output) |> ignore
            File.WriteAllBytes(output, required ("assets/" + relative) entries)

        api.Package, semantic, content

    /// Materializes content using the legacy single-set return shape.
    let materializeContent path destination =
        let package, semantic, content = materializeContentWithSets path destination
        package, semantic, content.Site

    let private parseVersion (value: string) =
        let invalid () = invalidOp $"Release version '{value}' is not a semantic version."
        if String.IsNullOrWhiteSpace value then invalid ()
        if value.Contains '+' then invalid ()
        let parts = value.Split('-', 2)
        let core = parts[0].Split('.')
        if core.Length <> 3 then invalid ()
        let number (text: string) =
            match Int64.TryParse text with
            | true, parsed when parsed >= 0L && (text = "0" || not (text.StartsWith '0')) -> parsed
            | _ -> invalid ()
        let prerelease =
            if parts.Length = 1 then None
            else
                let identifiers = parts[1].Split('.') |> Array.toList
                if identifiers.IsEmpty || identifiers |> List.exists String.IsNullOrWhiteSpace then invalid ()
                for identifier in identifiers do
                    match Int64.TryParse identifier with
                    | true, _ when identifier <> "0" && identifier.StartsWith '0' -> invalid ()
                    | _ -> ()
                Some identifiers
        number core[0], number core[1], number core[2], prerelease

    let private comparePrerelease left right =
        let compareIdentifier (left: string) (right: string) =
            match Int64.TryParse left, Int64.TryParse right with
            | (true, leftNumber), (true, rightNumber) -> compare leftNumber rightNumber
            | (true, _), (false, _) -> -1
            | (false, _), (true, _) -> 1
            | _ -> StringComparer.Ordinal.Compare(left, right)
        let rec loop left right =
            match left, right with
            | [], [] -> 0
            | [], _ -> -1
            | _, [] -> 1
            | leftHead :: leftTail, rightHead :: rightTail ->
                let compared = compareIdentifier leftHead rightHead
                if compared = 0 then loop leftTail rightTail else compared
        match left, right with
        | None, None -> 0
        | None, Some _ -> 1
        | Some _, None -> -1
        | Some leftIds, Some rightIds -> loop leftIds rightIds

    /// Compares semantic versions according to SemVer precedence.
    let compareVersions left right =
        let leftMajor, leftMinor, leftPatch, leftPrerelease = parseVersion left
        let rightMajor, rightMinor, rightPatch, rightPrerelease = parseVersion right
        let core = compare (leftMajor, leftMinor, leftPatch) (rightMajor, rightMinor, rightPatch)
        if core = 0 then comparePrerelease leftPrerelease rightPrerelease else core

    /// Sorts a history newest-first and makes its newest entry current.
    let normalizeHistoryIndex (index: ReleaseHistoryIndex) =
        let entries = index.Entries |> List.sortWith (fun left right -> compareVersions right.Version left.Version)
        if entries.IsEmpty then invalidOp "Release history index must contain at least one entry."
        if entries |> List.countBy _.Version |> List.exists (fun (_, count) -> count > 1) then
            invalidOp "Release history index contains duplicate versions."
        { index with CurrentVersion = entries.Head.Version; Entries = entries }

    /// Writes a history index in normalized semantic-version order.
    let saveHistoryIndex path index =
        let normalized = normalizeHistoryIndex index
        let directory = Path.GetDirectoryName(Path.GetFullPath path)
        Directory.CreateDirectory directory |> ignore
        File.WriteAllText(path, Json.serialize historyIndexCodec normalized + Environment.NewLine)

    /// Loads a capsule history index and validates its structural invariants.
    let loadHistoryIndex path =
        if not (File.Exists path) then invalidOp $"Release history index is missing: {path}"
        let index = Json.deserialize historyIndexCodec (File.ReadAllText path)
        if index.SchemaVersion <> HistoryIndexSchemaVersion then
            invalidOp $"Unsupported release history index schema {index.SchemaVersion}; expected {HistoryIndexSchemaVersion}."
        if index.Entries.IsEmpty then invalidOp "Release history index must contain at least one entry."
        index.Entries |> List.iter (fun entry -> parseVersion entry.Version |> ignore)
        if index.Entries |> List.countBy _.Version |> List.exists (fun (_, count) -> count > 1) then
            invalidOp "Release history index contains duplicate versions."
        if index.Entries |> List.exists (fun entry -> entry.Version = index.CurrentVersion) |> not then
            invalidOp $"Current history version {index.CurrentVersion} has no capsule entry."
        let normalized = normalizeHistoryIndex index
        if normalized.Entries |> List.map _.Version <> (index.Entries |> List.map _.Version) then
            invalidOp "Release history entries must be ordered newest-first."
        if index.CurrentVersion <> normalized.CurrentVersion then
            invalidOp $"Current history version {index.CurrentVersion} is not the newest release {normalized.CurrentVersion}."
        for entry in index.Entries do
            match entry.CapsulePath, entry.CapsuleUrl with
            | Some path, None when not (String.IsNullOrWhiteSpace path) -> ()
            | None, Some url when not (String.IsNullOrWhiteSpace url) -> ()
            | _ -> invalidOp $"Release {entry.Version} must declare exactly one of CapsulePath or CapsuleUrl."
            if entry.CapsuleSha256.Length <> 64
               || entry.CapsuleSha256 |> Seq.exists (fun value -> not (Uri.IsHexDigit value)) then
                invalidOp $"Release {entry.Version} has an invalid SHA-256 checksum."
        index

    /// Resolves a local or remote capsule into the checksum-addressed download cache.
    let acquireWithRetries attempts indexRoot cacheRoot (entry: ReleaseHistoryEntry) =
        if attempts < 1 then invalidArg "attempts" "Capsule download attempts must be at least one."
        let verify path =
            let actual = History.sha256 path
            if not (actual.Equals(entry.CapsuleSha256, StringComparison.OrdinalIgnoreCase)) then
                invalidOp $"Release capsule checksum mismatch for {entry.Version}: expected {entry.CapsuleSha256}, got {actual}."
            path

        match entry.CapsulePath, entry.CapsuleUrl with
        | Some relative, None -> Path.GetFullPath(Path.Combine(indexRoot, relative)) |> verify
        | None, Some source ->
            let uri =
                match Uri.TryCreate(source, UriKind.Absolute) with
                | true, value when value.Scheme = Uri.UriSchemeHttps -> value
                | _ -> invalidOp $"Release {entry.Version} capsule URL must use HTTPS."
            Directory.CreateDirectory cacheRoot |> ignore
            let cached = Path.Combine(cacheRoot, entry.CapsuleSha256.ToLowerInvariant() + ".livedocs.zip")
            if File.Exists cached then verify cached
            else
                let transientHttp (error: HttpRequestException) =
                    if not error.StatusCode.HasValue then true
                    else
                        let status = int error.StatusCode.Value
                        status = 408 || status = 429 || status >= 500
                let rec download attempt =
                    let temporary = cached + ".download-" + Guid.NewGuid().ToString("N")
                    try
                        try
                            use client = new HttpClient()
                            use response = client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead).GetAwaiter().GetResult()
                            response.EnsureSuccessStatusCode() |> ignore
                            use sourceStream = response.Content.ReadAsStream()
                            use destination = File.Create temporary
                            sourceStream.CopyTo destination
                            destination.Dispose()
                            // A checksum mismatch is deterministic and must not be retried.
                            verify temporary |> ignore
                            File.Move(temporary, cached)
                            cached
                        with
                        | :? HttpRequestException as error when attempt < attempts && transientHttp error ->
                            Threading.Thread.Sleep(TimeSpan.FromSeconds(float attempt * 2.0))
                            download (attempt + 1)
                        | :? IOException when attempt < attempts ->
                            Threading.Thread.Sleep(TimeSpan.FromSeconds(float attempt * 2.0))
                            download (attempt + 1)
                        | :? Threading.Tasks.TaskCanceledException when attempt < attempts ->
                            Threading.Thread.Sleep(TimeSpan.FromSeconds(float attempt * 2.0))
                            download (attempt + 1)
                    finally
                        if File.Exists temporary then File.Delete temporary
                download 1
        | _ -> invalidOp $"Release {entry.Version} must declare exactly one capsule source."

    /// Resolves a capsule with the default transient download policy.
    let acquire indexRoot cacheRoot entry = acquireWithRetries 3 indexRoot cacheRoot entry
