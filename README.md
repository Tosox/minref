<h1 align="center"><img src="https://raw.githubusercontent.com/Tosox/minref/master/assets/icon.png" width="40" align="top" alt=""> MinRef</h1>

<p align="center">
  Usage-trimmed reference assemblies: for every binary dependency, a stub holding exactly the API you use.
</p>

<p align="center">
  <a href="https://github.com/Tosox/minref/actions/workflows/build.yml"><img src="https://github.com/Tosox/minref/actions/workflows/build.yml/badge.svg" alt="Build"></a>
  <a href="https://github.com/Tosox/minref/blob/master/LICENSE"><img src="https://img.shields.io/badge/license-GPL--3.0--or--later-blue.svg" alt="License: GPL-3.0-or-later"></a>
  <img src="https://img.shields.io/badge/.NET-8.0%2B-512BD4.svg" alt=".NET 8.0+">
</p>

Your project references DLLs you cannot commit - a game's `Assembly-CSharp.dll`, a vendor SDK - so
CI and contributors cannot build it. MinRef reads your **compiled** assemblies, works out what they
actually touch, and writes each dependency trimmed down to that: signatures only, no code. A 16 MB
game assembly typically becomes a few dozen KB. Commit the stubs and everyone can build.

[Refasmer](https://github.com/JetBrains/Refasmer) and [NStrip](https://github.com/BepInEx/NStrip)
keep an assembly's whole API. MinRef keeps only what you use.

## ✨ Features

- **One command** - `dotnet minref init` switches a whole repository and proves the result.
- **Nothing changes locally** - builds use the real assemblies where they exist, the stubs where they don't.
- **Always current** - every local Release build refreshes the stubs.
- **Verified** - a stub build is compared with the real one, method body by method body.
- **Reviewable** - an `.api.txt` beside each stub lists what it keeps, so changes show up in diffs.
- **Broad** - C#, VB and F#; SDK-style and old-style projects; publicizers, Harmony patches, WPF XAML.

## 📦 Install

Download the `.nupkg` from the [latest release](https://github.com/Tosox/minref/releases/latest),
then in its folder:

```sh
dotnet tool install -g MinRef --add-source .
```

What changed: [CHANGELOG](https://github.com/Tosox/minref/blob/master/CHANGELOG.md)

## 🚀 Quick start

In the root of a repository whose projects reference assemblies by `HintPath`:

```sh
dotnet minref init
```

It builds your projects, writes the stubs to `Stubs/`, adds one `<Import>` to each project,
gitignores the real assemblies, then rebuilds against the stubs alone and verifies the result.
Commit what it changed. → [All about init](https://github.com/Tosox/minref/blob/master/docs/init.md)

## 🛠️ Commands

| Command | What it does |
| --- | --- |
| `dotnet minref init [options]` | Switch a repository to stubs, and prove it. |
| `dotnet minref regenerate [<stubs dir>]` | Refresh the stubs. Runs by itself after local Release builds. |
| `dotnet minref generate --refs <dir> --out <dir> <assembly.dll>...` | The underlying step: trim the assemblies in `--refs` to what the given assemblies use. |
| `dotnet minref verify <expected.dll> <actual.dll>` | Compare a real build with a stub build. Exits non-zero on any difference. |

`dotnet minref --help` lists every option.

## 📁 What's in `Stubs/`

```
Stubs/
  MinRef.props              the one file your projects import
  minref.args               how `regenerate` re-creates the stubs
  Assembly-CSharp.dll       the trimmed reference assembly
  Assembly-CSharp.api.txt   a readable listing of what it keeps
```

## 🔍 How it works

- Reads the type and member references in your IL.
- Keeps base types and interfaces you derive from whole, since overrides leave no reference.
- Pairs `typeof` with string literals to recover `nameof` targets, such as Harmony patches.
- Closes over everything the kept items need, and replaces every method body with `throw null`.

→ [The full story](https://github.com/Tosox/minref/blob/master/docs/how-it-works.md)

## ⚠️ Limitations

- Stubs are a snapshot. If the dependency changes, a stub build still succeeds; build against the
  real assemblies now and then to catch drift.
- References added inside an MSBuild target, rather than declared as items, are not seen.
- A stub carries the names and signatures of the original. MinRef makes no claim about what you
  may redistribute.

## 🎮 Used by

- [SPT-AirFilterOnlyDrainsInRaid](https://github.com/Tosox/SPT-AirFilterOnlyDrainsInRaid) - an SPT mod
- [SPT-WeaponHolstering](https://github.com/Tosox/SPT-WeaponHolstering) - an SPT mod

Using MinRef? Open a PR to add yours.

## 🧪 Tests

```sh
python tests/run.py
```

A feature matrix: every C# feature from 7.3 to 14 across seven framework and language pairs, plus
scenarios for publicizers, multiple versions, F#, VB, XAML and more. Needs the .NET 10 SDK and Python 3.

## 📄 License

[GPL-3.0-or-later](https://github.com/Tosox/minref/blob/master/LICENSE), with an
[additional permission](https://github.com/Tosox/minref/blob/master/LICENSE-EXCEPTION) for its
output: what MinRef generates for you is yours to use under any terms.

---

<p align="center">
  <em>🤖 Built with substantial help from Claude Code · correctness is checked by the <a href="#-tests">test matrix</a></em>
</p>
