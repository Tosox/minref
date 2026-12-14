# MinRef

Usage-trimmed reference assemblies: for every binary dependency, a stub holding exactly the API you use.

Your project references DLLs you cannot commit - a game's `Assembly-CSharp.dll`, a vendor SDK - so
CI and contributors cannot build it. MinRef reads your **compiled** assemblies, works out what they
actually touch, and writes each dependency trimmed down to that: signatures only, no code. Commit
the stubs and everyone can build.

## 🚀 Quick start

In the root of a repository whose projects reference assemblies by `HintPath`:

```sh
dotnet minref init
```

It builds your projects, writes the stubs to `Stubs/`, adds one `<Import>` to each project,
gitignores the real assemblies, then rebuilds against the stubs alone and verifies the result.
Commit what it changed. Local builds keep using the real assemblies; every local Release build
refreshes the stubs.

## 🛠️ Commands

| Command | What it does |
| --- | --- |
| `dotnet minref init [options]` | Switch a repository to stubs, and prove it. |
| `dotnet minref regenerate [<stubs dir>]` | Refresh the stubs. Runs by itself after local Release builds. |
| `dotnet minref generate --refs <dir> --out <dir> <assembly.dll>...` | Trim the assemblies in `--refs` to what the given assemblies use. |
| `dotnet minref verify <expected.dll> <actual.dll>` | Compare a real build with a stub build. |

## 📚 More

- [README](https://github.com/Tosox/minref#readme)
- [All about init](https://github.com/Tosox/minref/blob/master/docs/init.md)
- [How it works](https://github.com/Tosox/minref/blob/master/docs/how-it-works.md)
- [Changelog](https://github.com/Tosox/minref/blob/master/CHANGELOG.md)

## 📄 License

GPL-3.0-or-later, with an
[additional permission](https://github.com/Tosox/minref/blob/master/LICENSE-EXCEPTION) for its
output: what MinRef generates for you is yours to use under any terms.
