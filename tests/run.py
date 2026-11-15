"""Feature matrix: every C# feature, at every language version, through MinRef and back.

  python tests/run.py [entry name ...]

For each (target framework, C# version) entry below:

  1. build tests/FeatureLib - the binary dependency - at that framework and language level,
  2. lay out a consumer repository: tests/Consumer at the same level, FeatureLib.dll in its lib/,
  3. `minref init` there; it builds against the DLL, generates, builds against the stubs alone and
     verifies the two (references, attributes and every method body),
  4. rebuild a copy with lib/ gone, as CI would, and verify that against the real build too.

Needs only the .NET SDK (10 or later, for the newest entry) and Python 3. Exit 0 only if every entry
passes. Work happens in a temporary directory, printed at the start.
"""
import os, shutil, subprocess, sys, tempfile

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
TESTS = os.path.join(ROOT, "tests")
MINREF = os.path.join(ROOT, "src", "MinRef", "bin", "Release", "net8.0", "minref.dll")

# name, target framework, LangVersion, feature level (the newest V<n> folder included), runtime.
# "legacy" is an old framework compiled with the newest C# - common for game mods: everything that needs
# no runtime support, with polyfilled attributes (*.runtime.cs files left out, Polyfills.cs put in).
ENTRIES = [
    ("net472-cs7.3", "net472", "7.3", 7, "modern"),
    ("netstandard2.0-cs7.3", "netstandard2.0", "7.3", 7, "modern"),
    ("netstandard2.1-cs8", "netstandard2.1", "8.0", 8, "modern"),
    ("net6.0-cs10", "net6.0", "10.0", 10, "modern"),
    ("net8.0-cs12", "net8.0", "12.0", 12, "modern"),
    ("net10.0-cs14", "net10.0", "14.0", 14, "modern"),
    ("netstandard2.1-cslatest", "netstandard2.1", "latest", 14, "legacy"),
]

CONSUMER = """<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>{tfm}</TargetFramework>
    <LangVersion>{lang}</LangVersion>
    <Nullable>disable</Nullable>
    <ImplicitUsings>disable</ImplicitUsings>
    <AllowUnsafeBlocks>true</AllowUnsafeBlocks>
    <!-- [CallerFilePath] compiles the source path in; the CI copy lives elsewhere, as on a real CI machine. -->
    <PathMap>$(MSBuildProjectDirectory)=/src</PathMap>
    <NoWarn>$(NoWarn);CS0067;CS0168;CS0219;CS8321</NoWarn>
  </PropertyGroup>
  <ItemGroup>
    <Reference Include="FeatureLib" HintPath="lib\\FeatureLib.dll" Private="false" />
  </ItemGroup>
  <ItemGroup>
{removes}
  </ItemGroup>
  <ItemGroup Condition="'{runtime}' == 'legacy'">
    <Compile Remove="**/*.runtime.cs" />
  </ItemGroup>
  <ItemGroup Condition="'{runtime}' != 'legacy'">
    <Compile Remove="Polyfills.cs" />
  </ItemGroup>
</Project>
"""


def run(cmd, cwd=None, check=True):
    p = subprocess.run(cmd, cwd=cwd, capture_output=True, text=True, timeout=900)
    out = p.stdout + p.stderr
    if check and p.returncode != 0:
        raise Failure(f"{' '.join(cmd)} exited {p.returncode}", out)
    return p.returncode, out


class Failure(Exception):
    def __init__(self, what, output):
        super().__init__(what)
        self.output = output


def entry(work, name, tfm, lang, level, runtime):
    base = os.path.join(work, name)
    shutil.rmtree(base, ignore_errors=True)
    lib_src, repo, ci = (os.path.join(base, x) for x in ("featurelib", "repo", "ci"))

    # 1. the dependency, built in its own copy so no two entries share obj/
    shutil.copytree(os.path.join(TESTS, "FeatureLib"), lib_src, ignore=shutil.ignore_patterns("bin", "obj"))
    project = os.path.join(lib_src, "FeatureLib.csproj")
    with open(project, encoding="utf-8") as f:
        text = f.read()
    # Written into the copy rather than passed as -p: a global TargetFramework confuses implicit restore.
    text = text.replace("<TargetFramework>netstandard2.0</TargetFramework>", f"<TargetFramework>{tfm}</TargetFramework>")
    text = text.replace("<FeatureLevel>7</FeatureLevel>", f"<FeatureLevel>{level}</FeatureLevel><LangVersion>{lang}</LangVersion>")
    text = text.replace("<Runtime>modern</Runtime>", f"<Runtime>{runtime}</Runtime>")
    with open(project, "w", encoding="utf-8") as f:
        f.write(text)
    run(["dotnet", "build", project, "-c", "Release", "-nologo", "-v", "q", "-o", os.path.join(repo, "lib")])

    # 2. the consumer repository
    shutil.copytree(os.path.join(TESTS, "Consumer"), repo, dirs_exist_ok=True, ignore=shutil.ignore_patterns("bin", "obj"))
    removes = "\n".join(f'    <Compile Remove="V{v}/**" />' for v in range(level + 1, 15))
    with open(os.path.join(repo, "Consumer.csproj"), "w", encoding="utf-8") as f:
        f.write(CONSUMER.format(tfm=tfm, lang=lang, removes=removes, runtime=runtime))

    # 3. init: builds, generates, builds against the stubs alone, verifies
    code, out = run(["dotnet", MINREF, "init"], cwd=repo, check=False)
    if code != 0:
        raise Failure("init failed", out)

    # 4. CI: the committed tree without the real DLL
    shutil.copytree(repo, ci, ignore=shutil.ignore_patterns("bin", "obj", "lib"))
    run(["dotnet", "build", os.path.join(ci, "Consumer.csproj"), "-c", "Release", "-nologo", "-v", "q",
         "-p:MinRefAutoRegenerate=false"])
    built = lambda r: os.path.join(r, "bin", "Release", tfm, "Consumer.dll")
    code, out = run(["dotnet", MINREF, "verify", built(repo), built(ci)], check=False)
    if code != 0:
        raise Failure("CI build differs", out)
    return out.strip().splitlines()[-1]


def main():
    wanted = set(sys.argv[1:])
    run(["dotnet", "build", os.path.join(ROOT, "src", "MinRef", "MinRef.csproj"), "-c", "Release", "-nologo", "-v", "q"])
    work = os.path.join(tempfile.gettempdir(), "minref-tests")
    print(f"work directory: {work}", flush=True)

    failed = []
    for name, tfm, lang, level, runtime in ENTRIES:
        if wanted and name not in wanted:
            continue
        try:
            print(f"PASS {name}: {entry(work, name, tfm, lang, level, runtime)}", flush=True)
        except Failure as failure:
            failed.append(name)
            print(f"FAIL {name}: {failure}", flush=True)
            print("\n".join("    " + line for line in failure.output.splitlines()[-60:]), flush=True)

    print(f"\n{len(failed)} failed" if failed else "\nall passed")
    sys.exit(1 if failed else 0)


main()
