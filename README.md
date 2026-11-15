# MinRef

Generate minimal, compilable reference assemblies for exactly the API surface your project uses
from a binary dependency.

Existing tools — [Refasmer], [NStrip], [GenAPI] — take one assembly and strip its bodies, keeping
the whole API. MinRef starts from the other end: it reads **your compiled assemblies**, works out
what they actually touch, and emits only that. For a mod referencing a 16 MB game assembly, that
is typically a few dozen KB of C# instead.

The point is not only size. A dependency you cannot redistribute cannot live in your repository,
so contributors and CI cannot build. Stubs can live there.

[Refasmer]: https://github.com/JetBrains/Refasmer
[NStrip]: https://github.com/BepInEx/NStrip
[GenAPI]: https://github.com/dotnet/sdk/blob/main/src/Compatibility/GenAPI/README.md

## Install

```
dotnet tool install -g MinRef
```

## Switch a repository over (one command)

If your projects reference assemblies you cannot (or should not) push by `HintPath` - DLLs committed
to a `lib/` folder, or read straight from a game or SDK install on your machine - run this once in
the repository root:

```
dotnet minref init
```

It asks MSBuild what each project references, so it does not matter where those files live or how
the paths are written (`lib\Foo.dll`, `C:\Games\X\Managed\Foo.dll`, `$(GameDir)\Managed\Foo.dll`).
Then it:

1. builds your projects against the real assemblies,
2. writes stubs for every assembly referenced that way to `Stubs/`,
3. adds one line to each of those projects, `<Import Project="Stubs\MinRef.props" />` - your
   `<Reference>` items stay exactly as they are,
4. gitignores the reference folders that are inside the repository,
5. rebuilds against the stubs alone and `verify`s the result against the real build, so a success
   message means a machine without the real assemblies compiles the same thing you do.

It ends by printing the `git rm --cached` command for anything that was committed. Commit the rest.

From then on, nothing changes in how you work:

- **Where the real assemblies exist** - your machine - builds use them, exactly as before.
- **Where they do not** - CI, a contributor's fresh clone - `MinRef.props` swaps those references
  for the stubs. Existing workflows need no changes.
- **Every local Release build refreshes `Stubs/`.** Start using a new API and the stubs pick it up;
  commit them along with the code. `dotnet minref regenerate` refreshes by hand;
  `-p:MinRefAutoRegenerate=false` turns the automatic refresh off.

What the stubs need is taken from your build, not configured: the target frameworks (several, if
you multi-target), the packages that actually supplied compile-time assemblies, at the versions
restore resolved, and any package sources the project declares itself. Assemblies the target
framework provides (`mscorlib`, `System.*`, `Microsoft.*`) and NuGet `packages` folders are never
stubbed. `regenerate` re-reads the projects each time, so a reference you add later is picked up
without rerunning `init`, and a `$(GameDir)` that differs between machines never ends up baked in.

Every `generate` option can be passed to `init` too, plus `--out` for a different stubs directory
and `--project <csproj>` (repeatable) to switch only some projects - for instance when another one
in the repository cannot build on this machine.

What `init` handles, because real projects do all of it: SDK-style and old-style (non-SDK)
projects, multi-targeting, `HintPath`s written directly, through `$(Properties)` or in
`Directory.Build.props`, references whose `Include` is the path itself (`<Reference
Include="..\lib\*.dll" />`), publicized references (`Publicize="true"`, Krafs.Publicizer), central
package management, and a repository-wide `Directory.Build.props` - `Stubs/` gets its own empty one,
so your build settings, analyzers and `TreatWarningsAsErrors` never reach the stub projects.

What it cannot fix: a project whose build itself needs the game - a post-build step that copies
into the install folder, an IL weaver run as a tool that is not installed, a package whose targets
fail without the game. Those do not build in CI with or without MinRef.

Removing files with `git rm --cached` keeps them in git history; rewrite it with
`git filter-repo --invert-paths --path <path>` if they must be gone.

## Use

```
dotnet minref init [generate options]
dotnet minref regenerate [<stubs dir>]
dotnet minref generate --refs <dir> --out <dir> [options] <assembly.dll>...
dotnet minref verify <expected.dll> <actual.dll> [--target <name>]...
```

`init` and `regenerate` are the workflow above; `generate` is the step they are built on.

`generate` reads **compiled output**, not source, which means you need one successful build against
the real assemblies first. That is not a bootstrapping problem, it is a refresh loop:

1. You have the dependency locally. Build normally.
2. `minref generate` to refresh the stubs.
3. Commit the stubs; gitignore the real assemblies.

Everyone else builds from the stubs and never needs the dependency at all.

### Example

```
dotnet minref generate \
  --refs lib --refs "C:\Games\SomeGame\Managed" --out Stubs \
  --target Game.Core --target Game.Networking \
  --tfm netstandard2.1 \
  --package SomeEngine.Modules:1.2.3 \
  src/MyMod/bin/Release/MyMod.dll
```

This writes `Stubs/<Assembly>/<Assembly>.cs` plus a `.csproj` per assembly, wired to each other
along the same dependency edges the real assemblies have, and the `minref.args` that `regenerate`
replays. Wiring them into your projects by hand means a `ProjectReference` to each with
`Private="false"` (so they never reach your output) and, when `Stubs/` sits inside a project's
directory, `<Compile Remove="Stubs/**" />` - otherwise the SDK's `**/*.cs` glob compiles them into
your own assembly. `init` writes a `MinRef.props` that does all of this.

### Options

| Option | Meaning |
| --- | --- |
| `--refs <dir>` | Directory holding real assemblies. Required; repeatable. |
| `--search <dir>` | Directory to resolve assemblies from without stubbing them (packages, the framework). Repeatable. |
| `--compile-reference <dll>` | An assembly the stub projects will compile against (framework, packages). Given these, members MinRef adds on speculation are kept only if their signatures would compile. Repeatable. |
| `--restore-source <url>` | Package source written into every generated project. Repeatable. |
| `--out <dir>` | Where to write the generated projects. Required. |
| `--target <name>` | Assembly to stub, by the name inside the file (a stripped copy may be renamed on disk). Repeatable. Defaults to every assembly in `--refs` — pass it when a directory also holds framework or engine assemblies you get elsewhere. |
| `--keep <file>` | Extra members to keep, one per line, `Namespace.Type` or `Namespace.Type::Member`. |
| `--keep-base <name>` | Full name of a base type outside the stubbed set to preserve. See below. |
| `--tfm <moniker>` | Target framework for generated projects; `a;b` to multi-target. Default `netstandard2.1`. |
| `--package <id:ver>` | `PackageReference` added to every generated project. Repeatable. |
| `--no-project` | Write only `.cs` files. |
| `--no-nameof-scan` | Do not recover members named through `nameof`. |

## How it finds what you use

Four channels, because no single one is complete:

1. **The TypeRef table** — every type your IL names.
2. **The MemberRef table** — every method, field and property accessor your IL touches.
3. **An inheritance scan** over your own types. Anything you derive from or implement is expanded
   to its *full* member set.
4. **A `nameof` scan** pairing types with strings - `ldtoken` with `ldstr` in a method body, which
   is what `typeof(X)` + `nameof(X.Y)` compiles down to, and the arguments of attributes on a type
   and its members, which is how Harmony patches are declared
   (`[HarmonyPatch(typeof(X), nameof(X.Y))]`, often split across a class and its methods).

Channels 3 and 4 exist for the same blind spot: `nameof`, `override` and interface implementations
all name a member without referencing it. Both deliberately over-include — a surplus member costs
three lines, a missing one costs a bug. A surplus member whose signature needs a type the stub
projects cannot see (Unity's `Span` overloads, on .NET Framework) is left out, since you could not
have been using it.

Members you reference that you could not normally see - through a publicized reference - are
emitted as `public`, so the stubs offer what your build compiled against.

The seeds then close over return types, parameter types, field types, base chains, interfaces,
generic constraints and nested declaring types. Enums carry their **real values**, because the
compiler inlines them and a renumbered stub compiles fine and then behaves differently. Every
`const` on a stubbed type is carried for the same reason: an inlined constant leaves no reference
behind, so no scan could tell which ones you use. For the same reason every public static class
that declares constants is carried whole - a type used only for a constant leaves no trace at all.
A constant on any other type nothing else references is still missed; that one fails to compile,
and `--keep` covers it.

More closures keep the stubs compiling: an `override` pulls in the declaration it overrides, however
far up the chain; a concrete class pulls in its overrides of any abstract member its bases expose;
one half of `==`/`!=` (and `<`/`>`, `<=`/`>=`, `true`/`false`) pulls in the other; and framework
interfaces a stubbed type implements (`IEnumerable<T>`, `IDisposable`...) are kept and implemented,
so conversions and `foreach` still work.

## The one thing you have to configure

MinRef drops base types that fall outside the stubbed set. That is what keeps an engine and its
serialization stack out of the graph — but a dropped base can change how your code compiles.

The canonical case is Unity. `UnityEngine.Object` overloads `==`, so `player == null` is true for a
destroyed object. Drop that base and the same line compiles to a plain reference comparison that
silently disagrees. Keeping `UnityEngine.MonoBehaviour` preserves the chain.

The rule: **preserve any base that carries operator overloads, conversions, or members that affect
overload resolution** — or that a generic constraint you satisfy names. Unity's
`Animator.GetBehaviours<T>() where T : StateMachineBehaviour` only accepts your type if that base
is kept; this one fails to compile rather than silently.

Kept by default: `System.Attribute`, `System.Exception`, `System.EventArgs`,
`UnityEngine.MonoBehaviour` and `UnityEngine.StateMachineBehaviour`. Add others with `--keep-base`.
`verify` (and `init`, which runs it) is how you find them rather than guess at them.

## Verify

```
dotnet minref verify real-built.dll stub-built.dll
```

Compares two builds of the same project — one against the real assemblies, one against the stubs:
their assembly, type and member reference tables, their attribute blobs, and every method body,
instruction for instruction. They should be identical; that equality is the entire claim the stubs
make. References alone are not enough: a stub can be referenced identically and still change what
you compile to — an inlined constant or default value, a lost `[CallerMemberName]`, a call that binds
to another overload or compiles to `callvirt` instead of `call`. Exits non-zero on any difference,
so it belongs in CI:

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
bodies included. It runs in CI on every push and needs only the .NET 10 SDK and Python 3.

## What you give up

Stubs are a snapshot of a surface that was correct when you generated them. If the dependency
changes underneath you, a stub build still succeeds and you find out at runtime.

Keep the real check by building against the real assemblies when they are present — the same step
that regenerates the stubs. Your machine catches drift; everyone else gets a small repository.

Note also that generated stubs are mechanically derived from the assembly you point at. They are
far smaller than a stripped copy, but they are not clean-room, and MinRef makes no claim about what
you may redistribute.

## Licence

MIT.
