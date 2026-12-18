module Program

open System.IO
open System.IO.Compression
open Nullean.Runna.Fs
open Proc.Fs

/// The build's targets; `./build.sh --help` lists them with these descriptions
type Target =
    /// clean known output locations
    | Clean
    /// Run build
    | Build
    /// Runs build then tests
    | Test
    /// Pack the NuGet packages into build/output
    | Generatepackages
    /// Validate the packed NuGet packages
    | Validatepackages
    /// Report public API changes against the previous release
    | Generateapichanges
    /// Build documentation and serve locally for preview
    | Docs

/// The library targets the test project is also run against (-p:LibraryTfm): the default run covers net10.0/net11.0 by
/// building for the test runtime; these are the builds that carry their own fallbacks for what the runtime lacks
let private fallbackTargets = [ "netstandard2.0"; "netstandard2.1"; "net7.0" ]

/// build/output, relative to the repository root
let private output = Paths.RootRelative Paths.Output.FullName

/// The packed .nupkg files, newest first
let private packages () =
    Paths.Output.GetFiles("*.nupkg") |> Seq.sortByDescending (fun f -> f.CreationTimeUtc) |> Seq.toList

/// The CLI's NuGet packages: `Mermaider.Cli` (the root, which only points at the others), `Mermaider.Cli.any` (the portable,
/// framework-dependent fallback) and one native AOT `Mermaider.Cli.<rid>` per RID in ToolPackageRuntimeIdentifiers
let private toolId = "Mermaider.Cli"
let private nativeRids = [ "linux-x64"; "linux-arm64"; "win-x64"; "win-arm64"; "osx-arm64" ]

type private Kind =
    | Library
    | ToolRoot
    | ToolPortable
    | ToolNative of rid: string

/// The package id: the file name without the version and the extension
let private packageId (package: FileInfo) =
    let name = Path.GetFileNameWithoutExtension package.Name
    let suffix = "." + Versions.current.Value
    if not (name.EndsWith suffix) then failwithf "%s does not have the version %s" package.Name Versions.current.Value
    name.Substring(0, name.Length - suffix.Length)

let private kindOf (id: string) =
    if id = toolId then ToolRoot
    elif id = toolId + ".any" then ToolPortable
    else
        match nativeRids |> List.tryFind (fun rid -> id = $"{toolId}.{rid}") with
        | Some rid -> ToolNative rid
        | None -> Library

let private entries (package: FileInfo) =
    use zip = ZipFile.OpenRead package.FullName
    zip.Entries |> Seq.map (fun e -> e.FullName) |> Seq.toList

let private readEntry (package: FileInfo) (name: string) =
    use zip = ZipFile.OpenRead package.FullName
    use reader = new StreamReader(zip.GetEntry(name).Open())
    reader.ReadToEnd()

/// nupkg-validator reads managed assemblies, which the root package (metadata only) and the native packages (one AOT
/// binary) do not have, and fails on a package without any. These two are checked for their own shape instead.
let private validateToolRoot (package: FileInfo) =
    let settings = "tools/any/any/DotnetToolSettings.xml"
    if not (List.contains settings (entries package)) then failwithf "%s has no %s" package.Name settings
    let xml = readEntry package settings
    for rid in nativeRids @ [ "any" ] do
        if not (xml.Contains $"Id=\"{toolId}.{rid}\"") then failwithf "%s does not point at %s.%s" package.Name toolId rid
    if not (xml.Contains "Command Name=\"mermaid\"") then failwithf "%s does not declare the mermaid command" package.Name
    printfn "%s: root package points at every RID package" package.Name

let private validateToolNative (package: FileInfo) (rid: string) =
    let binary = if rid.StartsWith "win-" then toolId + ".exe" else toolId
    let all = entries package
    for expected in [ $"tools/any/{rid}/DotnetToolSettings.xml"; $"tools/any/{rid}/{binary}" ] do
        if not (List.contains expected all) then failwithf "%s has no %s" package.Name expected
    // an AOT package carries no managed entry point, a managed one is the wrong package
    if List.contains $"tools/any/{rid}/{toolId}.dll" all then failwithf "%s carries a managed %s.dll, not a native binary" package.Name toolId
    printfn "%s: native binary for %s" package.Name rid

[<EntryPoint>]
let main argv =
    let app = RunnaApp<Target>("./build.sh", None)
    let port = app.Option<int>("--port", desc = "Port to use when serving documentation (default: 8000)", defaultValue = 8000)

    // `-s` skips what a target `requires`, never what it `composes`: build always cleans first
    app.Bind <| function
        | Clean -> target [] {
              if Paths.Output.Exists then Paths.Output.Delete true
              sh $"dotnet clean" }
        | Build -> command {
              composes [Clean] }
                   |> executes { sh $"dotnet build -c Release" }
        // global.json selects Microsoft.Testing.Platform, so this runs every TUnit test executable (Mermaider.Tests and
        // Sugiyama.Tests); on GitHub Actions TUnit writes its own summary of the run to GITHUB_STEP_SUMMARY
        // then Mermaider.Tests again per fallback target, against that build of the library (see the test project)
        | Test -> target [Build] {
              sh $"dotnet test -c Release"
              for tfm in fallbackTargets do
                  sh $"dotnet run -c Release --project tests/Mermaider.Tests/Mermaider.Tests.csproj -p:LibraryTfm={tfm}" }
        // A plain pack of the CLI also emits managed Mermaider.Cli.<rid> packages. They are not the real ones: those are
        // native AOT, packed on a runner of each platform (`dotnet pack src/Mermaider.Cli -r <rid>`, see ci.yml). Only
        // the libraries, the root and the portable `any` package are kept here.
        | Generatepackages -> target [] {
              sh $"dotnet pack -c Release -o {output}"
              for rid in nativeRids do
                  for managed in Paths.Output.GetFiles($"{toolId}.{rid}.*.nupkg") do
                      printfn "dropping %s (the managed build of the native package)" managed.Name
                      managed.Delete() }
        | Validatepackages -> target [] {
              let version = Versions.informational.Value
              for package in packages () do
                  match kindOf (packageId package) with
                  | ToolRoot -> validateToolRoot package
                  | ToolNative rid -> validateToolNative package rid
                  | Library | ToolPortable ->
                      let package = Paths.RootRelative package.FullName
                      sh $"dotnet nupkg-validator validate {package} -v {version} -k {Paths.SignKey} -t {output} -d Microsoft.Extensions.ObjectPool.dll" }
        | Generateapichanges -> target [] {
              let version = Versions.current.Value
              for package in packages () do
                  let id = packageId package
                  match kindOf id with
                  | Library ->
                      printfn "(%s) -> (%s)" id version
                      let report = Path.Combine(output, $"breaking-changes-{id}.md")
                      // quoted: an unquoted | would pipe
                      sh $"dotnet assembly-differ diff 'previous-nuget|{id}|{version}|{Paths.MainTFM}' 'directory|{Paths.ApiDiffOutput id}' -a --target {id} -f github-comment --output {report}"
                  | _ ->
                      // The CLI is an executable with no public API: its surface is the command line, which
                      // build/smoke-cli.sh checks. The native packages hold no managed assembly to diff, and the portable
                      // `any` package is the same code with a new id that has no previous release to diff against.
                      printfn "(%s) skipped: a tool package has no public .NET API to diff" id }
        | Docs -> target [] {
              Documentation.build ()
              Documentation.serve port.Value }

    app.RunAsync(argv).GetAwaiter().GetResult()
