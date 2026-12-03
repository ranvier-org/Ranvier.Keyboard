module Ranvier.Keyboard.Build.Probe

open System
open System.Globalization
open System.IO
open System.Text.Json
open System.Text.RegularExpressions
open System.Threading.Tasks
open Ranvier.Build

let private checkTimings (lines: string array) =
    let rows =
        lines
        |> Array.map (fun line -> line.Split (' ', StringSplitOptions.RemoveEmptyEntries))

    for name, samples in rows |> Array.groupBy Array.head do
        let ns =
            samples
            |> Array.map (fun row -> Double.Parse (row[1], CultureInfo.InvariantCulture))
            |> Array.sort

        if
            ns.Length <> 9
            || samples
               |> Array.exists (fun row ->
                   Int64.Parse (row[2], CultureInfo.InvariantCulture)
                   <> 0L)
        then
            failwith $"Unexpected samples or allocation for {name}"

        Console.WriteLine ($"{name}: median {ns[4]} ns/chord; 0 bytes per loop")

let private checkListing path =
    let listing = File.ReadAllText path

    let instructions name =
        let m =
            Regex.Match (
                listing,
                @"(?s)Assembly listing for method ChordExperiments\.Probe:"
                + name
                + @"\(.*?; Total bytes"
            )

        if not m.Success then
            failwith $"Missing listing for {name}"

        m.Value.Split ('\n')
        |> Array.filter (fun line -> Regex.IsMatch (line, "^       [a-z]"))
        |> Array.map (fun line -> line.Trim ())

    let actual = instructions "bitsCE"

    for name in [ "literal"; "directBits" ] do
        if
            Array.isEmpty actual
            || actual <> instructions name
        then
            failwith $"Instruction mismatch versus {name}"

    Console.WriteLine ($"Verified {actual.Length} matching instructions against both direct baselines. Disassembly: {path}")

let command root =
    command "measure-packaged" {
        description "Benchmark the published keyboard package and verify its generated instructions"

        stage "check packaged chord expressions" {
            let! version = Opt.string "--version" |> Opt.required
            let output = Path.Combine (root, "artifacts/packaged-chord-probe")
            let probe = Path.Combine (output, "bin/Probe/release/Probe.dll")
            let dump = Path.Combine (output, "jit-" + Guid.NewGuid().ToString("N") + ".asm")
            env "NUGET_PACKAGES" (Path.Combine (output, "packages"))
            env "NUGET_HTTP_CACHE_PATH" (Path.Combine (output, "http-cache"))

            Cmd.exec
                "dotnet"
                [
                    "build"
                    "experiments/ChordExpressions/Probe.fsproj"
                    "-c"
                    "Release"
                    "-p:KeyboardPackageVersion=" + version
                    "--artifacts-path"
                    output
                ]

            Proc.ofTask (fun _ ->
                use deps =
                    JsonDocument.Parse (File.ReadAllText (Path.ChangeExtension (probe, "deps.json")))

                let package =
                    deps.RootElement.GetProperty("libraries").GetProperty("Ranvier.Keyboard/" + version)

                if
                    package.GetProperty("type").GetString()
                    <> "package"
                then
                    failwith "Probe did not resolve the requested package"

                Task.FromResult ())

            stage "run and compare" {
                env "DOTNET_TieredCompilation" "0"
                env "DOTNET_JitDisasm" "ChordExperiments.Probe:*"
                env "DOTNET_JitStdOutFile" dump

                proc {
                    let! lines = Proc.lines (Cmd.exec "dotnet" [ probe ])
                    File.WriteAllLines (Path.Combine (output, "timings.txt"), lines)
                    checkTimings lines
                    checkListing dump
                }
            }
        }
    }
