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

If your projects reference committed DLLs by `HintPath` (a `References/` folder, say), run this
once in the repository root:

```
dotnet minref init
```

It builds your projects against the real DLLs and writes `Stubs/` beside `References/`. It then
replaces the projects' `<Reference>` items with one line,
`<Import Project="..\Stubs\MinRef.props" />`, and adds `References/` to `.gitignore`. Finally it
rebuilds against the stubs alone and `verify`s the result against the real build, so a success
message means CI will compile the same thing you do. Then:

```
git rm -r --cached References
git add -A
git commit -m "Build against MinRef stubs instead of committed references"
```

From then on, nothing changes in how you work:

- **Locally** (`References/` present) the projects build against the real DLLs, as before.
- **In CI or a fresh clone** (`References/` absent) they build against `Stubs/`. Your existing
  workflow needs no changes.
- **Every local Release build refreshes `Stubs/`.** When you start using a new game API, the stubs
  pick it up; commit them along with the code. Use `dotnet minref regenerate` to refresh by hand,
  and set `-p:MinRefAutoRegenerate=false` to stop the automatic refresh.

The target framework and `PackageReference`s for the stubs are taken from your projects; any
`generate` option below can be passed to `init` as well. The DLLs stay in git history until you
rewrite it (`git filter-repo --path References --invert-paths`).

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
  --refs References --out Stubs \
  --tfm netstandard2.1 \
  --package BepInEx.Core:5.* \
  --package UnityEngine.Modules:2022.3.43 \
  src/MyMod/bin/Release/MyMod.dll
```

This writes `Stubs/<Assembly>/<Assembly>.cs` plus a `.csproj` per assembly, wired to each other
along the same dependency edges the real assemblies have, and the `MinRef.props` and `minref.args`
that `init` and `regenerate` use. Import `MinRef.props` instead of referencing the stub projects
yourself: it also keeps them out of your output (`Private="false"`) and out of your own
compilation when `Stubs/` sits inside your project's directory, where the SDK's `**/*.cs` glob
would otherwise compile them into your assembly.

### Options

| Option | Meaning |
| --- | --- |
| `--refs <dir>` | Directory holding the real assemblies. Required. |
| `--out <dir>` | Where to write the generated projects. Required. |
| `--target <name>` | Assembly to stub, by assembly name — `Assembly-CSharp` even when the file is `hollowed.dll`. Repeatable. Defaults to every assembly in `--refs`. |
| `--keep <file>` | Extra members to keep, one per line, `Namespace.Type` or `Namespace.Type::Member`. |
| `--keep-base <name>` | Full name of a base type outside the stubbed set to preserve. See below. |
| `--tfm <moniker>` | Target framework for generated projects. Default `netstandard2.1`. |
| `--package <id:ver>` | `PackageReference` added to every generated project. Repeatable. |
| `--no-project` | Write only `.cs` files. |
| `--no-nameof-scan` | Do not recover members named through `nameof`. |

## How it finds what you use

Four channels, because no single one is complete:

1. **The TypeRef table** — every type your IL names.
2. **The MemberRef table** — every method, field and property accessor your IL touches.
3. **An inheritance scan** over your own types. Anything you derive from or implement is expanded
   to its *full* member set.
4. **An IL body scan** pairing `ldtoken` with `ldstr` in the same method, which is what
   `typeof(X)` + `nameof(X.Y)` compiles down to.

Channels 3 and 4 exist for the same blind spot: `nameof`, `override` and interface implementations
all name a member without referencing it. Channel 4 deliberately over-includes — a surplus member
costs three lines, a missing one costs a bug.

The seeds then close over return types, parameter types, field types, base chains, interfaces,
generic constraints and nested declaring types. Enums carry their **real values**, because the
compiler inlines them and a renumbered stub compiles fine and then behaves differently. Every
`const` on a stubbed type is carried for the same reason: an inlined constant leaves no reference
behind, so no scan could tell which ones you use.

Two more closures keep the stubs compiling: an `override` pulls in the base declaration it
overrides, and a concrete class pulls in its overrides of any abstract member its bases expose.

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

Compares the assembly, type and member reference tables of two builds of the same project — one
against the real assemblies, one against the stubs. They should be identical; that equality is the
entire claim the stubs make. Exits non-zero on any difference, so it belongs in CI:

```yaml
- run: dotnet build -c Release                       # against the committed stubs
- run: dotnet minref verify baseline.dll src/MyMod/bin/Release/MyMod.dll
```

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
