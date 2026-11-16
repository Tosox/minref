# How MinRef works

## What a stub is

Each stub is the real assembly with everything you do not use removed and every remaining method
body replaced by `throw null`. It is marked `[ReferenceAssembly]`, so no runtime loads it by
mistake. Everything else about what is left stays as it was - attributes, constants and default
values, base types, access modifiers, the strong-name key - so your compiler sees what it saw
before, minus what it never used. Mixed-mode (C++/CLI) assemblies are trimmed the same way; their
native code is never kept.

Each stub keeps the original's file name, because publicizers match by it. The `.api.txt` beside
it lists every kept type and member.

## Finding what you use

`generate` reads compiled output, not source, so it needs one successful build against the real
assemblies first. Four scans feed it, because no single one is complete:

1. **Type references** - every type your IL names.
2. **Member references** - every method, field and property accessor your IL touches.
3. **Inheritance** - anything you derive from or implement is kept with all its visible methods,
   base chain included. An `override` or interface implementation references nothing.
4. **`nameof`** - `typeof(X)` + `nameof(X.Y)` compiles to a type token and a string. Types are
   paired with strings from the same method body, and from the attributes on a type and its
   members, which is how Harmony patches are declared (`[HarmonyPatch(typeof(X), nameof(X.Y))]`).

Scans 3 and 4 over-include on purpose: a surplus member costs a few bytes, a missing one a bug.

More uses that leave no reference, and are collected too:

- named attribute arguments (`[ServerRpc(RequireOwnership = false)]`),
- the parameterless constructor a `new()` constraint needs (`Create<Widget>()`),
- namespaces named only by a `using` directive, read from the portable PDB,
- types and members used only in WPF XAML, read from the compiled BAML.

## Closing over the seeds

The kept items drag in what they point at: signature types, base types, interfaces, generic
constraints, declaring types and attribute types. Beyond that:

- **Inlined values** are kept though nothing references them: enum members, every `const` of a
  kept type, and public static classes that hold constants.
- **Overrides** come with the declaration they override, and with the overrides your receiver
  types can see - C# takes default arguments from the most derived one.
- **Structs** keep their instance fields and their `ToString` / `Equals` / `GetHashCode` overrides.
- **Events** keep both accessors, **delegates** their signature.
- **C# 14 extension members** keep the declarations the compiler binds them through.
- **Facades** (Unity's `UnityEngine.dll`, which forwards every type to its modules) get a stub of
  the forwarders that lead to kept types.

## Why the Debug build is read too

`Debug.Assert(x.IsValid)` is `[Conditional("DEBUG")]`: a Release build drops the call, arguments
and all, yet the compiler still binds those arguments. The same goes for `#if DEBUG` code. So
`init` and `regenerate` read both configurations.

## Verify

```sh
dotnet minref verify real-built.dll stub-built.dll
```

Compares two builds of one project - one against the real assemblies, one against the stubs:
assembly references (public key tokens included), type and member references, attribute blobs,
every method body instruction for instruction, and compiled XAML. They should be identical; that
equality is the whole claim the stubs make.

References alone are not enough. A stub can be referenced identically and still change what you
compile to: an inlined constant or default value, a lost `[CallerMemberName]`, a call that binds
to another overload.

It exits non-zero on any difference, so it fits in CI:

```yaml
- run: dotnet build -c Release                       # against the committed stubs
- run: dotnet minref verify baseline.dll src/MyMod/bin/Release/MyMod.dll
```

## Using `generate` by hand

```sh
dotnet minref generate \
  --refs lib --refs "C:\Games\SomeGame\Managed" --out Stubs \
  --target Game.Core --target Game.Networking \
  src/MyMod/bin/Release/MyMod.dll
```

| Option | Meaning |
| --- | --- |
| `--refs <dir>` | Directory holding real assemblies. Required; repeatable. |
| `--out <dir>` | Where to write the trimmed assemblies. Required. |
| `--search <dir>` | Directory to resolve assemblies from without trimming them. Repeatable. |
| `--target <name>` | Assembly to trim, by the name inside the file. Repeatable. Default: every assembly in `--refs`. |
| `--keep <file>` | Extra members to keep, one per line: `Namespace.Type` or `Namespace.Type::Member`. |
| `--no-nameof-scan` | Do not recover members named through `nameof`. |

This writes each trimmed DLL with its `.api.txt`, and the `minref.args` that `regenerate` replays.
Reference each DLL with `Private="false"`; `init` writes a `MinRef.props` that does this for you.

## How MinRef is tested

`tests/run.py` builds a library declaring every C# feature from 7.3 to 14 and a consumer using
each one, at seven framework and language pairs - `net472` on C# 7.3 up to `net10.0` on C# 14,
plus `netstandard2.1` with the newest C# and polyfilled attributes, as game mods usually are. Each
pair goes through `init` and a build without the real assembly, and must verify identical. Further
scenarios cover two versions of one library, F#, VB, XAML, publicizers, facades, merged libraries,
submodules and more. It runs in CI on every push.

## What you give up

Stubs are a snapshot of a surface that was correct when you generated them. If the dependency
changes underneath you, a stub build still succeeds and you find out at run time. Building against
the real assemblies when they are present - the same step that regenerates the stubs - keeps that
check: your machine catches drift, everyone else gets a small repository.

The trimmed assemblies are mechanically derived from the ones you point at. They keep the names
and signatures you use and none of the code - the same kind of reference assembly modding
communities already publish - but that is not clean-room, and MinRef makes no claim about what you
may redistribute. The [output exception](../LICENSE-EXCEPTION) covers MinRef's part only.
