# init and regenerate

## What `init` does

Run it once in the repository root. It asks MSBuild what each project references, so it does not
matter where the files live or how the paths are written (`lib\Foo.dll`,
`C:\Games\X\Managed\Foo.dll`, `$(GameDir)\Managed\Foo.dll`). Then it:

1. builds your projects against the real assemblies, in Release and in Debug,
2. writes a trimmed copy of every assembly referenced by `HintPath` to `Stubs/`, covering what
   either build uses,
3. adds one line to each project, `<Import Project="Stubs\MinRef.props" />` - your `<Reference>`
   items stay as they are,
4. gitignores the reference files inside the repository (a whole folder only when it holds nothing
   else), except those the build also ships, which stay committed,
5. rebuilds against the stubs alone, in both configurations, and verifies each result against the
   real build.

It ends by printing the `git rm --cached` command for anything that was committed. Those files stay
in git history; rewrite it with `git filter-repo --invert-paths --path <path>` if they must be gone.

## After init

- **Where the real assemblies exist**, builds use them, exactly as before.
- **Where they do not** (CI, a fresh clone), `MinRef.props` points those references at the stubs.
  Each reference keeps its own settings (`Publicize`, aliases). Existing workflows need no changes.
- **Every local Release build refreshes `Stubs/`.** Start using a new API and the stubs pick it up;
  commit them with the code. A build where nothing changed costs about half a second.
  `-p:MinRefAutoRegenerate=false` turns the refresh off; `dotnet minref regenerate` runs it by hand.

`regenerate` re-reads the projects each time, so a reference added later is picked up without
rerunning `init`, and a `$(GameDir)` that differs between machines is never baked in.

## Options

| Option | Meaning |
| --- | --- |
| `--out <dir>` | The stubs directory. Default: `Stubs`. |
| `--project <file>` | Switch only this project. Repeatable. For when another one cannot build on this machine. |
| `--exclude <assembly>` | A reference that must stay real and committed. Repeatable. |
| `--msbuild vs\|<path>` | Build with Visual Studio's MSBuild.exe instead of `dotnet`. |
| `--target <name>` | Stub only this assembly. Repeatable. Also stubs a framework assembly that is otherwise skipped. |
| `--keep <file>` | Extra members to keep, one per line: `Namespace.Type` or `Namespace.Type::Member`. |
| `--no-nameof-scan` | Do not recover members named through `nameof`. |

### `--msbuild vs`

Some projects only Visual Studio's MSBuild.exe can build: an old-style WinForms project with binary
`.resx` resources (error MSB3822 under `dotnet`), or T4 templates. `--msbuild vs` finds the newest
Visual Studio with vswhere on each run. A path to an `MSBuild.exe` works too, but `vs` keeps your
install path out of the committed `minref.args`.

## What is supported

- C#, Visual Basic and F# projects, SDK-style and old-style, single- and multi-targeted.
- `HintPath`s written directly, through `$(Properties)`, or in `Directory.Build.props` /
  `Directory.Build.targets`; references whose `Include` is the path (`Include="..\lib\*.dll"`).
- Publicized references (`Publicize="true"`, Krafs.Publicizer) and extern aliases.
- Projects that only build inside their solution (importing through `$(SolutionDir)`).
- Several versions of one assembly: each gets its own stub in `<Name>.<Version>/`, and each
  project is pointed at its own.

## What is never stubbed

- **Framework assemblies.** Recognised by the keys .NET signs them with, not by name, so a
  vendor's `Microsoft.Office.Interop.Excel.dll` is stubbed like any other. `--target` overrides.
- **NuGet `packages` folders.** A CI restore fills them.
- **COM interop references with `EmbedInteropTypes`.** The compiler copies their interfaces into
  your assembly, and COM calls them by position.
- **Libraries merged into your output** (ILRepack, ILMerge). They ship inside your DLL, so `init`
  keeps them real and committed, and says so.
- **Projects in git submodules.** They belong to another repository; `init` leaves them alone and
  warns when they need an assembly it stops committing.

## Copy-local references

A stub is never copied into your build output. A reference the real build copies there (its
`Private` is not `false`) is fine when a host provides it at run time, and missing from a CI
build's output when your release bundles it. `init` lists such references:

- set `Private=false` on what the host provides,
- pass `--exclude <assembly>` for what you ship. Rerunning `init` with `--exclude` also takes
  those files back out of the `.gitignore` block.

## Game paths and deploy steps

Set the path to the game or host in `Directory.Build.props`, or a local file it imports that is
not committed:

```xml
<!-- Directory.Build.props -->
<Project>
  <Import Project="Directory.Build.local.props" Condition="Exists('Directory.Build.local.props')" />
</Project>
```

Not in `.csproj.user` or `Directory.Build.targets`: those are read after `MinRef.props`, so it
would not see the real assemblies there, and `init` stops with an error saying so.

A step that copies your build into the game works in CI as long as it only runs when the path is
set. Builds MinRef starts itself - `init` runs up to six, and a refresh builds Debug - set
`MinRefBuild=true`, so the step can skip them too:

```xml
<!-- Directory.Build.targets -->
<Project>
  <Target Name="Deploy" AfterTargets="Build"
          Condition="'$(DeployDir)' != '' And '$(MinRefBuild)' != 'true'">
    <Copy SourceFiles="$(TargetPath)" DestinationFolder="$(DeployDir)" />
  </Target>
</Project>
```

## When the stub build fails

One thing no build shows: an enum used only as a number, `(int)Flags.Middle`, compiles to the
number alone. When that leaves the stub build short of a name, `init` stops and prints the `--keep`
lines that fix it. Put them in a file and rerun `init --keep <file>`.

## What init cannot fix

- A project whose build itself needs the game - an IL weaver run from the install folder, or a
  deploy step that runs even when the path is not set. Those do not build in CI with or without
  MinRef; see [Game paths and deploy steps](#game-paths-and-deploy-steps) for the copy case.
- References added inside an MSBuild target rather than declared as items. `init` reads what
  MSBuild declares before any target runs, and names such targets when it finds them. Declare the
  references in a top-level `ItemGroup` instead; a property can still compute the path.
- A reference defined in a `Directory.Build.targets` outside the repository. `init` refuses rather
  than edit a file it cannot commit.
