# MinRef

Usage-trimmed reference assemblies: for every binary dependency your project uses, a copy holding
exactly the API surface you use - and nothing else.

Existing tools - [Refasmer], [NStrip] - take one assembly and strip its method bodies, keeping the
whole API. MinRef starts from the other end: it reads **your compiled assemblies**, works out what
they actually touch, and trims each dependency down to that. For a mod referencing a 16 MB game
assembly, the result is typically a few dozen KB.

The point is not only size. A dependency you cannot redistribute in full cannot live in your
repository, so contributors and CI cannot build. A trimmed reference assembly - no code, only the
signatures you use - can.

[Refasmer]: https://github.com/JetBrains/Refasmer
[NStrip]: https://github.com/BepInEx/NStrip

## Install

```
dotnet tool install -g MinRef
```

## Switch a repository over (one command)

If your projects reference assemblies by `HintPath` - DLLs committed to a `lib/` folder, or read
straight from a game or SDK install on your machine - run this once in the repository root:

```
dotnet minref init
```

It asks MSBuild what each project references, so it does not matter where those files live or how
the paths are written (`lib\Foo.dll`, `C:\Games\X\Managed\Foo.dll`, `$(GameDir)\Managed\Foo.dll`).
C#, Visual Basic and F# projects are all read, and a project that only builds inside its solution
(importing through `$(SolutionDir)`) is evaluated the way the solution would. Then it:

1. builds your projects against the real assemblies, in Release and in Debug,
2. writes a trimmed copy of every assembly referenced that way to `Stubs/`, covering what either
   build uses,
3. adds one line to each of those projects, `<Import Project="Stubs\MinRef.props" />` - your
   `<Reference>` items stay exactly as they are,
4. gitignores the reference files inside the repository - a whole folder only when it holds nothing
   else - except those the build also ships (embedded, or copied to the output), which stay committed,
5. rebuilds against the stubs alone, in both configurations, and `verify`s each result against the
   real build, so a success message means a machine without the real assemblies compiles exactly
   what you do.

It ends by printing the `git rm --cached` command for anything that was committed. Commit the rest.

From then on, nothing changes in how you work:

- **Where the real assemblies exist** - your machine - builds use them, exactly as before.
- **Where they do not** - CI, a contributor's fresh clone - `MinRef.props` points those references at
  the stubs instead. Each reference keeps its own settings (`Publicize`, aliases), so a publicizer
  still applies. Existing workflows need no changes.
- **Every local Release build refreshes `Stubs/`.** Start using a new API and the stubs pick it up;
  commit them along with the code. A build where nothing changed costs about half a second per
  project: the refresh stops at once when its inputs are as it last saw them, and MinRef never rewrites a file
  whose content is the same. `dotnet minref regenerate` refreshes by hand;
  `-p:MinRefAutoRegenerate=false` turns the automatic refresh off.

`regenerate` re-reads the projects each time, so a reference you add later is picked up without
rerunning `init`, and a `$(GameDir)` that differs between machines never ends up baked in.
Assemblies the target framework provides and NuGet `packages` folders are never stubbed. The
framework's are recognised by the keys .NET signs them with (Unity's and Mono's copies of `mscorlib`
and `System.*` carry the same), not by name, so a vendor's `Microsoft.Office.Interop.Excel.dll` or
`Microsoft.Web.WebView2.Core.dll` is stubbed like any other. `--target` stubs one regardless. A COM
interop reference with `EmbedInteropTypes` is never stubbed: the compiler copies its interfaces into
your assembly, and COM calls them by position, so they must come from the real one. Neither is a
library merged into your output after compiling (ILRepack, ILMerge): it ships inside your DLL, so `init`
keeps it real and committed, and says so.

`init` takes `--out` for a different stubs directory, `--project <csproj>` (repeatable) to switch
only some projects - for instance when another one cannot build on this machine -
`--exclude <assembly>` (repeatable) for a reference that must stay real and committed, and the
`--target`, `--keep` and `--no-nameof-scan` options below.

Some projects only Visual Studio's MSBuild.exe can build - an old-style WinForms project whose forms
carry images (binary `.resx`, error MSB3822 under `dotnet`), or T4 templates. `--msbuild vs` makes
MinRef build with the newest Visual Studio's MSBuild.exe, found with vswhere on each run; a path to
an `MSBuild.exe` works too, but `vs` keeps your machine's install path out of the committed
`minref.args`. Regenerate uses the same.

A stub is never copied into your build output. A reference the real build copies there (its
`Private` is not `false`) is fine when a host provides it at run time - a game, KeePass - and
missing from a CI build's output when your release bundles it. `init` lists such references: set
`Private=false` on what the host provides, `--exclude` what you ship. Rerunning `init` with
`--exclude` also takes those files back out of the `.gitignore` block it wrote.

What `init` handles, because real projects do all of it: SDK-style and old-style (non-SDK)
projects, multi-targeting, `HintPath`s written directly, through `$(Properties)` or in
`Directory.Build.props`, references whose `Include` is the path itself (`<Reference
Include="..\lib\*.dll" />`), and publicized references (`Publicize="true"`, Krafs.Publicizer).

What it cannot fix: a project whose build itself needs the game - a post-build step that copies
into the install folder, an IL weaver run as a tool that is not installed. Those do not build in CI
with or without MinRef.

Removing files with `git rm --cached` keeps them in git history; rewrite it with
`git filter-repo --invert-paths --path <path>` if they must be gone.

## What is in `Stubs/`

```
Stubs/
  MinRef.props              the one file your projects import
  minref.args               how `regenerate` re-creates the stubs
  Assembly-CSharp.dll       the trimmed reference assembly
  Assembly-CSharp.api.txt   a readable listing of what it keeps
  ...
```

Each stub keeps the original's file name (publicizers such as Krafs.Publicizer match by it). When your
projects reference several versions of one assembly, each version gets a folder, `<Name>.<Version>/`.

Each `.dll` is the real assembly with everything you do not use removed and every remaining method
body replaced by `throw null`, marked `[ReferenceAssembly]` so no runtime will load it by mistake.
Everything else about what is left stays exactly as it was - attributes, constants and default
values, base types, access modifiers, the strong-name key - so your compiler sees what it saw
before, minus what it never used. The `.api.txt` beside it lists every kept type and member, so a
change in what you use shows up as a readable diff in review.

When your projects build against more than one version of an assembly - a project per SDK release,
`AcDbMgd` 24.3 for AutoCAD 2024 next to 25.0 for 2025 - each version gets its own stub,
`AcDbMgd.24.3.0.0.dll` and `AcDbMgd.25.0.0.0.dll`, and each project is pointed at its own.

## Use

```
dotnet minref init [options]
dotnet minref regenerate [<stubs dir>]
dotnet minref generate --refs <dir> --out <dir> [options] <assembly.dll>...
dotnet minref verify <expected.dll> <actual.dll> [--target <name>]...
```

`init` and `regenerate` are the workflow above; `generate` is the step they are built on. It reads
**compiled output**, not source, so it needs one successful build against the real assemblies first
- which is a refresh loop rather than a bootstrapping problem: you have the dependency locally,
build, regenerate, commit the stubs. Everyone else builds from the stubs.

### Example

```
dotnet minref generate \
  --refs lib --refs "C:\Games\SomeGame\Managed" --out Stubs \
  --target Game.Core --target Game.Networking \
  src/MyMod/bin/Release/MyMod.dll
```

This writes the trimmed DLL and its `.api.txt` per assembly, under the original's file name, and the
`minref.args` that `regenerate` replays. To use them by hand, reference each DLL with
`Private="false"`; `init` writes a `MinRef.props` that does it for you.

### Options

| Option | Meaning |
| --- | --- |
| `--refs <dir>` | Directory holding real assemblies. Required; repeatable. |
| `--out <dir>` | Where to write the trimmed assemblies. Required. |
| `--search <dir>` | Directory to resolve assemblies from without trimming them (packages, the framework). Repeatable. |
| `--target <name>` | Assembly to trim, by the name inside the file (a stripped copy may be renamed on disk). Repeatable. Defaults to every assembly in `--refs` - pass it when a directory also holds framework or engine assemblies you get elsewhere. |
| `--keep <file>` | Extra members to keep, one per line, `Namespace.Type` or `Namespace.Type::Member`. |
| `--no-nameof-scan` | Do not recover members named through `nameof`. |

## How it finds what you use

Four channels, because no single one is complete:

1. **The TypeRef table** - every type your IL names.
2. **The MemberRef table** - every method, field and property accessor your IL touches.
3. **An inheritance scan** over your own types. Anything you derive from or implement is kept with
   its *full* member set, its whole base chain included.
4. **A `nameof` scan** pairing types with strings - `ldtoken` with `ldstr` in a method body, which
   is what `typeof(X)` + `nameof(X.Y)` compiles down to, and the arguments of attributes on a type
   and its members, which is how Harmony patches are declared
   (`[HarmonyPatch(typeof(X), nameof(X.Y))]`, often split across a class and its methods).

Channels 3 and 4 exist for the same blind spot: `nameof`, `override` and interface implementations
all name a member without referencing it. Both deliberately over-include - a surplus member costs
a few bytes, a missing one costs a bug. Named attribute arguments (`[ServerRpc(RequireOwnership =
false)]`) are another reference that leaves no trace, and are collected too.

The seeds then close over what the kept items point at: signature types, base types, interfaces,
generic constraints, declaring types, the attribute types they carry. Values your compiler inlines
are kept even though nothing references them: enum members, every `const` of a kept type, and
public static classes holding constants (a type used only for a constant leaves no trace at all).
An override comes with the declaration it overrides, and the overrides your receiver types can see
come along too - C# takes default arguments from the most derived one. A type passed for a `new()`
parameter, `Create<Widget>()` or a `Factory<Widget>` field, keeps the constructor that satisfies the
constraint, which the compiled code never names. Structs keep their instance
fields and their overrides (`"id: " + value` calls an overridden `ToString` and boxes otherwise),
events both accessors, delegates their signature, and C# 14 extension members the
declarations the compiler binds them through.

A `using` directive must name a namespace that exists even when nothing from it is used, and leaves
nothing in the IL; the portable PDB records it, so an imported namespace keeps its smallest type (with
no portable PDB, the failed stub build's `--keep` suggestion names that type instead). A
facade - Unity's `UnityEngine.dll`, which forwards every type to its modules - gets a stub of the
forwarders that lead to kept types: older libraries still name `[UnityEngine]Component`.

The Debug build is read as well as the Release one. `Debug.Assert(x.IsValid)` and `Debug.Print`
are `[Conditional("DEBUG")]`: a Release build drops the call, arguments and all, yet the compiler
still binds those arguments - so does `#if DEBUG` code in a Debug build. One thing no build shows: an
enum used only as a number, `(int)Flags.Middle`, compiles to the number alone. When that leaves the
stub build short of a name, `init` stops and prints the `--keep` lines that fix it, found in the real
assemblies; put them in a file and rerun `init --keep <file>`.

Mixed-mode (C++/CLI) assemblies such as the Revit API are trimmed like any other: their native code
is never kept, so the stub is plain IL.

WPF markup is read too. XAML compiles to BAML, a resource inside your assembly, so a control you
use only in markup - `<fancy:Gauge Value="42" />`, a style's `TargetType`, an attached property -
leaves nothing in the IL. MinRef reads the BAML for the types and members it names, and `verify`
compares it as well.

## Verify

```
dotnet minref verify real-built.dll stub-built.dll
```

Compares two builds of the same project - one against the real assemblies, one against the stubs:
their assembly references (public key tokens included), type and member reference tables, attribute
blobs, and every method body, instruction for instruction. They should be identical; that equality
is the entire claim the stubs make. References alone are not enough: a stub can be referenced
identically and still change what you compile to - an inlined constant or default value, a lost
`[CallerMemberName]`, a call that binds to another overload. Exits non-zero on any difference, so
it belongs in CI:

```yaml
- run: dotnet build -c Release                       # against the committed stubs
- run: dotnet minref verify baseline.dll src/MyMod/bin/Release/MyMod.dll
```

## How MinRef itself is tested

`tests/run.py` is a feature matrix: a library declaring every C# feature from 7.3 to 14 (records,
`init`, `required`, static abstract members, extension members, interpolated string handlers, inline
arrays, `params` collections...) and a consumer using each one, built at seven framework / C#
version pairs - `net472` and `netstandard2.0` on C# 7.3 up to `net10.0` on C# 14, plus
`netstandard2.1` with the newest C# and polyfilled attributes, as game mods usually are. Each pair
goes through `init` and a build without the real assembly, and must `verify` identical, method
bodies included. One more scenario puts two consumers in one repository, each built against its own
version of the library, and checks each gets its own version's stub. It runs in CI on every push and needs only the .NET 10 SDK and Python 3.

## What you give up

Stubs are a snapshot of a surface that was correct when you generated them. If the dependency
changes underneath you, a stub build still succeeds and you find out at runtime.

Keep the real check by building against the real assemblies when they are present - the same step
that regenerates the stubs. Your machine catches drift; everyone else gets a small repository.

A project only Visual Studio's MSBuild.exe can build needs `--msbuild vs` (above). Out of reach are
references added inside an MSBuild target rather than declared as items (a target that finds the game through
Steam's library folders at build time): `init` reads the references MSBuild declares, before any
target runs. It names such targets when it finds them; declaring the references in a top-level
`ItemGroup` instead - a property can still compute the path - makes them visible.

The trimmed assemblies are mechanically derived from the ones you point at: they keep the names and
signatures you use and none of the code. That is far less than the original, and the same kind of
reference assembly modding communities already publish - but it is not clean-room, and MinRef
makes no claim about what you may redistribute.

## Licence

MinRef is licensed under the [GNU GPL v3](LICENSE) or later, with an
[additional permission for its output](LICENSE-EXCEPTION.txt). Changes to MinRef itself stay open
source; what it generates for you - `MinRef.props`, `minref.args`, the trimmed assemblies and their
listings - you may use and distribute under any terms, and using MinRef never puts your project
under the GPL.

That permission is MinRef's to give for MinRef's part only. A trimmed assembly also carries names,
signatures and constants of the assembly it was made from, which stay subject to their owner's terms
(see [What you give up](#what-you-give-up)).
