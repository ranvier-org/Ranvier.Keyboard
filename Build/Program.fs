module Ranvier.Keyboard.Build.Program

open System
open System.IO
open System.Runtime.InteropServices
open Ranvier.Build
open Ranvier.Build.Recipes
open Ranvier.Build.Tui

type CheckGroup =
    | All
    | FableGroup
    | DotnetGroup
    | AotGroup

module Spec =
    let private findRepoRoot () : string =
        let rec searchUp (dir: string) =
            if File.Exists (Path.Combine (dir, "Ranvier.Keyboard.slnx")) then
                ValueSome dir
            else
                match Directory.GetParent dir |> Option.ofObj with
                | Some parent -> searchUp parent.FullName
                | None -> ValueNone

        match searchUp AppContext.BaseDirectory with
        | ValueSome found -> found
        | ValueNone -> invalidOp "Could not locate Ranvier.Keyboard.slnx above the build executable."

    let root = findRepoRoot ()
    let solution = "Ranvier.Keyboard.slnx"
    let library = "src/Ranvier.Keyboard/Ranvier.Keyboard.fsproj"
    let dom = "src/Ranvier.Keyboard.Dom/Ranvier.Keyboard.Dom.fsproj"
    let fableDom = "src/Fable.Ranvier.Keyboard.Dom/Fable.Ranvier.Keyboard.Dom.fsproj"
    /// The packed projects: the core library first, then the DOM adapters that reference it.
    let packages = [ library; dom; fableDom ]
    let unitTests = "tests/Ranvier.Keyboard.Tests/Ranvier.Keyboard.Tests.fsproj"
    let aotSmoke = "tests/Ranvier.Keyboard.AotSmoke/Ranvier.Keyboard.AotSmoke.fsproj"
    let fableSmoke = "fable/Ranvier.Keyboard.Smoke.Fable"
    /// External Ranvier packages checked for matching traced and untraced ids.
    let externalCorePackages = [ "Ranvier.Dom"; "Fable.Ranvier.Dom" ]

    let formatSpec: Dotnet.FantomasConfig =
        {
            Root = root
            Paths = []
            BatchMaxChars = Dotnet.DefaultBatchMaxChars
        }

module Options =
    let group: Opt<CheckGroup> =
        Opt.choices "--group" [ "all", All; "dotnet", DotnetGroup; "fable", FableGroup; "aot", AotGroup ]
        |> Opt.def All
        |> Opt.description "Checks to run: all, dotnet, fable, or aot (default: all)"


module Stages =
    let restore =
        Dotnet.Stages.restore
            {
                Root = Spec.root
                Solution = Spec.solution
                IsolateTools = true
            }

    let build =
        Dotnet.Stages.build
            {
                Projects = Spec.packages @ [ Spec.unitTests ]
                ExtraArgs = [ "-m:1"; "--no-restore" ]
            }

    let checks (groupInput: Input<CheckGroup>) : Stage =
        stage "checks" {
            let! group = groupInput

            stage "dotnet" {
                when' (group = All || group = DotnetGroup)
                Dotnet.Stages.testTracedAndUntraced [ Spec.unitTests ]
            }

            stage "fable" {
                when' (group = All || group = FableGroup)
                cmd $"dotnet fickl {Spec.fableSmoke} -e .fs.js -o dist/fable-smoke -c Release --noCache"
                Cmd.exec "node" [ "dist/fable-smoke/Main.fs.js" ]
            }

            stage "aot" {
                when' (group = All || group = AotGroup)

                Dotnet.Stages.aotSmoke
                    {
                        Project = Spec.aotSmoke
                        OutputDir = "artifacts/aot"
                        ExecutableName = "Ranvier.Keyboard.AotSmoke"
                        Rid = RuntimeInformation.RuntimeIdentifier
                    }
            }
        }
        |> Stage.whenNot Dotnet.Opts.skipTests "--skip-tests enabled"

    let pack =
        stage "pack and verify" {
            Cohort.Stages.packDual
                {
                    Root = Spec.root
                    Projects = Spec.packages
                    OutputDir = "bin"
                    ExternalCorePackages = Spec.externalCorePackages
                }

            Cmd.exec "node" [ ".github/scripts/fable-sources.cjs"; "bin" ]
        }

    let publish =
        Cohort.Stages.nugetPush
            {
                Glob = "bin/*.nupkg"
                SourceUrl = "https://api.nuget.org/v3/index.json"
            }

[<EntryPoint>]
let main argv =
    runCli argv {
        cliName "build"
        description "Ranvier.Keyboard development, validation and releases"
        workdir Spec.root
        unsetEnv "MSBUILD_EXE_PATH"
        unsetEnv "MSBuildExtensionsPath"
        unsetEnv "MSBuildSDKsPath"
        unsetEnv "MSBuildLoadMicrosoftTargetsReadOnly"
        unsetEnv "MSBUILDENSURESTDOUTFORTASKPROCESSES"
        tui

        command "tools" {
            description "Restore pinned tools individually to avoid SDK tool-metadata collisions on fresh runners"
            Dotnet.Stages.restoreToolsIsolated Spec.root
        }

        Cohort.Commands.dev
            {
                Root = Spec.root
                Solution = Spec.solution
                CoreRanvierRootDefault = "../Ranvier"
                ExtraSiblings = []
            }

        command "build" {
            description "Build the library and unit tests"
            Stages.restore
            Stages.build
        }

        command "test" {
            alias "tests"
            description "Run the checks; --group selects a CI shard (default: all)"
            Stages.restore
            Stages.build
            Stages.checks Options.group
        }

        command "ci" {
            description "Run all CI gates locally and pack the validated libraries"
            Stages.restore
            Dotnet.Stages.fantomasCheck Spec.formatSpec
            Stages.build
            Stages.checks (Input.ret All)
            Stages.pack
        }

        command "format" {
            description "Format F# source files (--dry-format to check without rewriting)"
            Stages.restore
            Dotnet.Stages.fantomas Spec.formatSpec
        }

        command "pack" {
            description "Pack all packages, untraced and traced, and verify them with packages.cjs"
            Stages.restore
            Stages.pack
        }

        command "publish-artifacts" {
            description "Upload previously validated packages downloaded from CI"
            Stages.publish
        }

        command "publish" {
            description "Validate, pack, and publish packages to NuGet (--dry-publish to skip upload)"
            Stages.restore
            Stages.build
            Stages.checks (Input.ret All)
            Stages.pack
            Stages.publish
        }

        command "docs" {
            description "Build and link-check documentation (--watch to serve it)"
            Stages.restore

            stage "documentation" {
                let! watch = Opt.flag "--watch" |> Opt.alias "-w"

                Cmd.exec
                    "dotnet"
                    [
                        "run"
                        "--project"
                        "docs/docs.fsproj"
                        "--"
                        if watch then "watch" else "build"
                    ]
            }
        }

        Probe.command Spec.root

        command "bump" {
            description "Calculate release versions with EasyBuild.ShipIt in local mode"
            ShipIt.Stages.bumpLocal Spec.root
        }

        ShipIt.Commands.shipit Spec.root
    }
