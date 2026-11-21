"""Feature matrix: every C# feature, at every language version, through MinRef and back.

  python tests/run.py [entry name ...]

For each (target framework, C# version) entry below:

  1. build tests/FeatureLib - the binary dependency - at that framework and language level,
  2. lay out a consumer repository: tests/Consumer at the same level, FeatureLib.dll in its lib/,
  3. `minref init` there; it builds against the DLL, generates, builds against the stubs alone and
     verifies the two (references, attributes and every method body),
  4. rebuild a copy with lib/ gone, as CI would, and verify that against the real build too.

Further scenarios, each described at its function:

  two-versions               two consumers on two versions of FeatureLib; each gets its own stub
  keep-suggestion            an enum used only as a number; init names the --keep line
  fsharp, vb                 F# and VB consumers
  vendor-named               a Microsoft.* assembly no framework provides is stubbed all the same
  xaml                       a control library used only from WPF markup
  facade                     a type named through a forwarder, and a referenced DLL that also ships
  copy-local                 a reference the release ships by copy; init warns, --exclude keeps it
  msbuild                    net472 through Visual Studio's MSBuild.exe; SKIP without one
  nopia                      a COM interop reference with EmbedInteropTypes is never stubbed
  merged                     a library merged into the output stays real and committed
  publicizer                 Krafs.Publicizer reading private members through versioned stubs
  alias                      an extern alias on a path reference
  strong-name                a full assembly name as Include, SpecificVersion on
  directory-props            the reference in Directory.Build.props
  directory-targets          ... in Directory.Build.targets
  directory-targets-nested   ... in a file Directory.Build.targets imports
  directory-targets-outside  ... in a file outside the repository, which init must refuse
  library                    an unstubbed library whose overload names a type the consumer never does
  submodule                  a project in a git submodule is left alone, with a warning
  dirty                      the build stamps git's dirty state, which init's own edits change
  deploy                     a deploy step skips the builds MinRef starts, but not the project's own
  unset-property             a HintPath built from a property that is not set; init names it
  csproj-user                the game path set in .csproj.user, read after MinRef.props

Needs only the .NET SDK (10 or later, for the newest entry) and Python 3. Exit 0 only if every entry
passes. Work happens in a temporary directory, printed at the start.
"""
import os, shutil, stat, subprocess, sys, tempfile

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
    <Reference Include="FeatureLib" HintPath="{hint}" Private="false" />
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

FSHARP = """<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net8.0</TargetFramework>
    <AssemblyName>Consumer</AssemblyName>
    <PathMap>$(MSBuildProjectDirectory)=/src</PathMap>
  </PropertyGroup>
  <ItemGroup>
    <Compile Include="Uses.fs" />
  </ItemGroup>
  <ItemGroup>
    <Reference Include="FeatureLib" HintPath="lib\\FeatureLib.dll" Private="false" />
  </ItemGroup>
</Project>
"""

VBASIC = """<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net8.0</TargetFramework>
    <AssemblyName>Consumer</AssemblyName>
    <RootNamespace></RootNamespace>
    <PathMap>$(MSBuildProjectDirectory)=/src</PathMap>
    <!-- BC40056/BC40057: a file-level/project-level Imports naming a namespace that does not exist -
         a stub missing it. -->
    <WarningsAsErrors>$(WarningsAsErrors);BC40056;BC40057</WarningsAsErrors>
  </PropertyGroup>
  <ItemGroup>
    <Import Include="FeatureLib.Unimported" />
    <Reference Include="FeatureLib" HintPath="lib\\FeatureLib.dll" Private="false" />
  </ItemGroup>
</Project>
"""

# Aliases on a path reference: carried onto the stub by MinRef.props.
ALIAS_CONSUMER = """<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>netstandard2.0</TargetFramework>
    <AssemblyName>Consumer</AssemblyName>
    <PathMap>$(MSBuildProjectDirectory)=/src</PathMap>
  </PropertyGroup>
  <ItemGroup>
    <Reference Include="lib\\FeatureLib.dll" Aliases="fl" Private="false" />
  </ItemGroup>
</Project>
"""

# EnableWindowsTargeting: WPF builds on Linux too (CI runs there).
XAML_LIB = """<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net8.0-windows</TargetFramework>
    <UseWPF>true</UseWPF>
    <EnableWindowsTargeting>true</EnableWindowsTargeting>
    <AssemblyName>Fancy.Controls</AssemblyName>
  </PropertyGroup>
</Project>
"""

XAML_APP = """<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Library</OutputType>
    <TargetFramework>net8.0-windows</TargetFramework>
    <UseWPF>true</UseWPF>
    <EnableWindowsTargeting>true</EnableWindowsTargeting>
    <AssemblyName>Consumer</AssemblyName>
    <PathMap>$(MSBuildProjectDirectory)=/src</PathMap>
  </PropertyGroup>
  <ItemGroup>
    <Reference Include="Fancy.Controls" HintPath="..\\lib\\Fancy.Controls.dll" Private="false" />
  </ItemGroup>
</Project>
"""


class Skip(Exception):
    """The environment cannot run the scenario at all - before MinRef is involved."""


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


def entry(work, name, tfm, lang, level, runtime, init_args=()):
    base, repo, ci = scenario(work, name)

    # 1. the dependency, built in its own copy so no two entries share obj/
    build_lib(os.path.join(base, "featurelib"), tfm, lang, level, runtime, "1.2.3.4", os.path.join(repo, "lib"))

    # 2. the consumer repository
    write_consumer(repo, tfm, lang, level, runtime, "lib\\FeatureLib.dll")

    # 3. init: builds, generates, builds against the stubs alone, verifies
    init(repo, *init_args)

    # 4. CI: the committed tree without the real DLL
    return ci_verify(repo, ci, [("Consumer.csproj", tfm)])


def two_versions(work):
    """Consumer A builds against FeatureLib 1.0 (C# 7.3 features), B against 2.0 (C# 8 ones as well)."""
    base, repo, ci = scenario(work, "two-versions")

    for tag, level in (("v1", 7), ("v2", 8)):
        build_lib(os.path.join(base, "featurelib-" + tag), "netstandard2.1", "8.0", level, "modern",
                  tag[1] + ".0.0.0", os.path.join(repo, "lib", tag))
    write_consumer(os.path.join(repo, "A"), "netstandard2.1", "8.0", 7, "modern", "..\\lib\\v1\\FeatureLib.dll")
    write_consumer(os.path.join(repo, "B"), "netstandard2.1", "8.0", 8, "modern", "..\\lib\\v2\\FeatureLib.dll")

    init(repo)
    # One folder per version, the original file name inside: what publicizers match by.
    root = os.path.join(repo, "Stubs")
    stubs = sorted(os.path.relpath(os.path.join(d, f), root).replace(os.sep, "/")
                   for d, _, files in os.walk(root) for f in files if f.endswith(".dll"))
    if stubs != ["FeatureLib.1.0.0.0/FeatureLib.dll", "FeatureLib.2.0.0.0/FeatureLib.dll"]:
        raise Failure("expected one stub per version", "Stubs/: " + ", ".join(stubs))

    return ci_verify(repo, ci, [(os.path.join("A", "Consumer.csproj"), "netstandard2.1"),
                                (os.path.join("B", "Consumer.csproj"), "netstandard2.1")])


def keep_suggestion(work):
    """(int)InlinedOnly.Two compiles to 2 alone: init must fail, name the --keep line, and pass with it."""
    base, repo, ci = scenario(work, "keep-suggestion")

    build_lib(os.path.join(base, "featurelib"), "net8.0", "12.0", 7, "modern", "1.2.3.4", os.path.join(repo, "lib"))
    write_consumer(repo, "net8.0", "12.0", 7, "modern", "lib\\FeatureLib.dll")
    write(os.path.join(repo, "InlinedOnly.cs"), "static class UsesInlinedOnly { static int Value() => (int)FeatureLib.InlinedOnly.Two; }\n")

    code, out = run(["dotnet", MINREF, "init"], cwd=repo, check=False)
    if code == 0 or "         FeatureLib.InlinedOnly\n" not in out.replace("\r\n", "\n"):
        raise Failure("init did not name the --keep line", out)

    # The advice, followed literally.
    write(os.path.join(repo, "minref.keep"), "FeatureLib.InlinedOnly\n")
    init(repo, "--keep", "minref.keep")

    return ci_verify(repo, ci, [("Consumer.csproj", "net8.0")])


def fsharp(work):
    """An F# consumer: init finds .fsproj, and F# compiles the same against the stub."""
    base, repo, ci = scenario(work, "fsharp")

    build_lib(os.path.join(base, "featurelib"), "netstandard2.0", "7.3", 7, "modern", "1.2.3.4", os.path.join(repo, "lib"))
    shutil.copytree(os.path.join(TESTS, "FSharpConsumer"), repo, dirs_exist_ok=True, ignore=shutil.ignore_patterns("bin", "obj"))
    write(os.path.join(repo, "FSharpConsumer.fsproj"), FSHARP)

    init(repo)
    return ci_verify(repo, ci, [("FSharpConsumer.fsproj", "net8.0")])


def vendor_named(work):
    """Microsoft.FeatureLib is unsigned: the framework is told apart by signing key, not by name."""
    base, repo, ci = scenario(work, "vendor-named")

    build_lib(os.path.join(base, "featurelib"), "netstandard2.0", "7.3", 7, "modern", "1.2.3.4", os.path.join(repo, "lib"),
              assembly="Microsoft.FeatureLib")
    write_consumer(repo, "netstandard2.0", "7.3", 7, "modern", "lib\\Microsoft.FeatureLib.dll")
    project = os.path.join(repo, "Consumer.csproj")
    text = read(project)
    write(project, text.replace('Include="FeatureLib"', 'Include="Microsoft.FeatureLib"'))

    init(repo)
    return ci_verify(repo, ci, [("Consumer.csproj", "netstandard2.0")])


def xaml(work):
    """Gauge, its properties, an attached property and a style's TargetType: used only in BAML."""
    base, repo, ci = scenario(work, "xaml")
    lib_src = os.path.join(base, "controls")

    shutil.copytree(os.path.join(TESTS, "Xaml", "Controls"), lib_src)
    write(os.path.join(lib_src, "Controls.csproj"), XAML_LIB)
    shutil.copytree(os.path.join(TESTS, "Xaml", "App"), os.path.join(repo, "App"))
    write(os.path.join(repo, "App", "Consumer.csproj"), XAML_APP)

    # Before MinRef: can this machine build WPF at all?
    try:
        run(["dotnet", "build", os.path.join(lib_src, "Controls.csproj"), "-c", "Release", "-nologo", "-v", "q",
             "-o", os.path.join(repo, "lib")])
        run(["dotnet", "build", os.path.join(repo, "App", "Consumer.csproj"), "-c", "Release", "-nologo", "-v", "q"])
    except Failure as failure:
        raise Skip("this machine cannot build WPF: " + failure.output.strip().splitlines()[-1])
    shutil.rmtree(os.path.join(repo, "App", "bin")); shutil.rmtree(os.path.join(repo, "App", "obj"))

    init(repo)
    listing = read(os.path.join(repo, "Stubs", "Fancy.Controls.api.txt"))
    if "Fancy.Controls.Unused" in listing or "NeverSet" in listing:
        raise Failure("kept what the XAML does not use", listing)

    return ci_verify(repo, ci, [(os.path.join("App", "Consumer.csproj"), "net8.0-windows")])

FACADE_LIB = """<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>netstandard2.0</TargetFramework>
    <AssemblyName>{name}</AssemblyName>
    <AssemblyVersion>1.0.0.0</AssemblyVersion>
  </PropertyGroup>
  <ItemGroup>
{references}
  </ItemGroup>
</Project>
"""

FACADE_CONSUMER = """<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>netstandard2.0</TargetFramework>
    <AssemblyName>Consumer</AssemblyName>
    <PathMap>$(MSBuildProjectDirectory)=/src</PathMap>
  </PropertyGroup>
  <ItemGroup>
    <Reference Include="Engine" HintPath="lib\\Engine.dll" Private="false" />
    <Reference Include="Engine.Core" HintPath="lib\\Engine.Core.dll" Private="false" />
    <Reference Include="Tween" HintPath="lib\\Tween.dll" Private="false" />
    <!-- Shipped as well as referenced: it must stay committed. -->
    <EmbeddedResource Include="lib\\Tween.dll" />
  </ItemGroup>
</Project>
"""


def facade(work):
    """Unity's history in miniature. Tween was built when Engine still defined Component; Engine is now a
    facade forwarding it to Engine.Core. Kill(this [Engine]Component) compiles only through the facade."""
    base, repo, ci = scenario(work, "facade")
    lib = os.path.join(repo, "lib")

    def library(name, source, references=""):
        directory = os.path.join(base, name)
        os.makedirs(directory, exist_ok=True)
        write(os.path.join(directory, name + ".csproj"), FACADE_LIB.format(name=name.split("-")[0], references=references))
        write(os.path.join(directory, "Source.cs"), source)
        out = os.path.join(base, name, "out")
        run(["dotnet", "build", os.path.join(directory, name + ".csproj"), "-c", "Release", "-nologo", "-v", "q", "-o", out])
        return os.path.join(out, name.split("-")[0] + ".dll")

    component = "namespace Engine { public class Component { public int Id; } }\n"
    old_engine = library("Engine-old", component)
    core = library("Engine.Core", component)
    tween = library("Tween", "namespace Tween { public static class Extensions { public static void Kill(this Engine.Component c) { } } }\n",
                    f'    <Reference Include="Engine" HintPath="{old_engine}" />')
    facade_dll = library("Engine-facade", "[assembly: System.Runtime.CompilerServices.TypeForwardedTo(typeof(Engine.Component))]\n",
                         f'    <Reference Include="Engine.Core" HintPath="{core}" />')

    os.makedirs(lib)
    for dll in (facade_dll, core, tween):
        shutil.copy(dll, lib)
    write(os.path.join(repo, "Consumer.csproj"), FACADE_CONSUMER)
    write(os.path.join(repo, "Uses.cs"), "using Tween;\npublic static class Uses { public static void Run() => new Engine.Component().Kill(); }\n")

    code, out = run(["dotnet", MINREF, "init"], cwd=repo, check=False)
    if code != 0:
        raise Failure("init failed", out)
    if not os.path.exists(os.path.join(repo, "Stubs", "Engine.dll")):
        raise Failure("the facade got no stub", out)
    ignored = read(os.path.join(repo, ".gitignore"))
    if "Tween" in ignored or "/lib/\n" in ignored or "Tween.dll" in out.split("These stay committed")[0].split("git rm")[-1]:
        raise Failure("a shipped file was untracked", ignored + out)

    # CI: what is committed - Tween.dll stays, the rest goes.
    shutil.copytree(repo, ci, ignore=shutil.ignore_patterns("bin", "obj"))
    for dll in ("Engine.dll", "Engine.Core.dll"):
        os.remove(os.path.join(ci, "lib", dll))
    run(["dotnet", "build", os.path.join(ci, "Consumer.csproj"), "-c", "Release", "-nologo", "-v", "q", "-p:MinRefAutoRegenerate=false"])
    built = lambda r: os.path.join(r, "bin", "Release", "netstandard2.0", "Consumer.dll")
    code, out = run(["dotnet", MINREF, "verify", built(repo), built(ci)], check=False)
    if code != 0:
        raise Failure("CI build differs", out)
    return out.strip().splitlines()[-1]

COPY_LOCAL_CONSUMER = """<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>netstandard2.0</TargetFramework>
    <AssemblyName>Consumer</AssemblyName>
    <PathMap>$(MSBuildProjectDirectory)=/src</PathMap>
  </PropertyGroup>
  <ItemGroup>
    <!-- The host provides it at run time. -->
    <Reference Include="FeatureLib" HintPath="lib\\FeatureLib.dll" Private="false" />
    <!-- The release ships it: copied into the output. -->
    <Reference Include="Bundled" HintPath="lib\\Bundled.dll" />
  </ItemGroup>
</Project>
"""


def copy_local(work):
    """A reference the real build copies into its output: init warns, --exclude keeps it real and committed."""
    base, repo, ci = scenario(work, "copy-local")
    lib = os.path.join(repo, "lib")

    build_lib(os.path.join(base, "featurelib"), "netstandard2.0", "7.3", 7, "modern", "1.2.3.4", lib)
    bundled = os.path.join(base, "bundled")
    os.makedirs(bundled)
    write(os.path.join(bundled, "Bundled.csproj"), '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>netstandard2.0</TargetFramework></PropertyGroup></Project>\n')
    write(os.path.join(bundled, "Json.cs"), "namespace Bundled { public static class Json { public static string Write(object o) => \"{}\"; } }\n")
    run(["dotnet", "build", os.path.join(bundled, "Bundled.csproj"), "-c", "Release", "-nologo", "-v", "q", "-o", lib])

    write(os.path.join(repo, "Consumer.csproj"), COPY_LOCAL_CONSUMER)
    write(os.path.join(repo, "Uses.cs"), "public static class Uses { public static string Run() => Bundled.Json.Write(new FeatureLib.Derived()); }\n")

    # 1. The warning names the copied one only.
    code, out = run(["dotnet", MINREF, "init"], cwd=repo, check=False)
    warning = out.split("warning: the real build copies", 1)[-1] if "warning: the real build copies" in out else ""
    if code != 0 or "Bundled" not in warning or "FeatureLib" in warning or "--exclude Bundled" not in warning:
        raise Failure("init did not name the copied reference", out)

    # 2. --exclude: no stub, out of the .gitignore block again, still real in the build.
    code, out = run(["dotnet", MINREF, "init", "--exclude", "Bundled"], cwd=repo, check=False)
    ignored = read(os.path.join(repo, ".gitignore"))
    if code != 0 or "Bundled" in ignored or os.path.exists(os.path.join(repo, "Stubs", "Bundled.dll")):
        raise Failure("--exclude did not keep Bundled real and committed", ignored + out)

    # 3. CI: FeatureLib gone, Bundled committed - and in the output, the real one.
    shutil.copytree(repo, ci, ignore=shutil.ignore_patterns("bin", "obj"))
    os.remove(os.path.join(ci, "lib", "FeatureLib.dll"))
    run(["dotnet", "build", os.path.join(ci, "Consumer.csproj"), "-c", "Release", "-nologo", "-v", "q", "-p:MinRefAutoRegenerate=false"])
    output = lambda r, name: os.path.join(r, "bin", "Release", "netstandard2.0", name)
    shipped = output(ci, "Bundled.dll")
    if not os.path.exists(shipped) or os.path.getsize(shipped) != os.path.getsize(os.path.join(lib, "Bundled.dll")):
        raise Failure("the CI output lacks the real Bundled.dll", shipped)
    code, out = run(["dotnet", MINREF, "verify", output(repo, "Consumer.dll"), output(ci, "Consumer.dll")], check=False)
    if code != 0:
        raise Failure("CI build differs", out)
    return out.strip().splitlines()[-1]


def msbuild(work):
    """The net472 entry with every build through Visual Studio's MSBuild.exe, found by vswhere."""
    vswhere = os.path.join(os.environ.get("ProgramFiles(x86)", ""), "Microsoft Visual Studio", "Installer", "vswhere.exe")
    if not os.path.exists(vswhere):
        raise Skip("no Visual Studio here (vswhere)")
    return entry(work, "msbuild", "net472", "7.3", 7, "modern", init_args=("--msbuild", "vs"))

NOPIA_CONSUMER = """<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net472</TargetFramework>
    <AssemblyName>Consumer</AssemblyName>
    <PathMap>$(MSBuildProjectDirectory)=/src</PathMap>
  </PropertyGroup>
  <ItemGroup>
    <Reference Include="FeatureLib" HintPath="lib\\FeatureLib.dll" Private="false" />
    <Reference Include="FakeOffice" HintPath="interop\\FakeOffice.dll" EmbedInteropTypes="true" Private="false" />
  </ItemGroup>
</Project>
"""

NOPIA_INTEROP = """using System.Runtime.InteropServices;
[assembly: ImportedFromTypeLib("FakeOffice")]
[assembly: Guid("6a1f8f2e-0e57-4c8d-9f1b-6e2d6b5b1c01")]
namespace FakeOffice
{
    [ComImport, Guid("6a1f8f2e-0e57-4c8d-9f1b-6e2d6b5b1c02"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IWorkbook { void First(); int Second(); void Third(); }
}
"""


def nopia(work):
    """Office-style interop with EmbedInteropTypes: never stubbed, so it stays committed and embeds whole."""
    base, repo, ci = scenario(work, "nopia")

    build_lib(os.path.join(base, "featurelib"), "netstandard2.0", "7.3", 7, "modern", "1.2.3.4", os.path.join(repo, "lib"))
    interop = os.path.join(base, "interop")
    os.makedirs(interop)
    write(os.path.join(interop, "FakeOffice.csproj"), '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net472</TargetFramework></PropertyGroup></Project>\n')
    write(os.path.join(interop, "Interop.cs"), NOPIA_INTEROP)
    run(["dotnet", "build", os.path.join(interop, "FakeOffice.csproj"), "-c", "Release", "-nologo", "-v", "q",
         "-o", os.path.join(repo, "interop")])

    write(os.path.join(repo, "Consumer.csproj"), NOPIA_CONSUMER)
    write(os.path.join(repo, "Uses.cs"), "public static class Uses { public static int Run(object o) => ((FakeOffice.IWorkbook)o).Second() + new FeatureLib.Derived().Value; }\n")

    init(repo)
    if os.path.exists(os.path.join(repo, "Stubs", "FakeOffice.dll")):
        raise Failure("an embedded interop assembly was stubbed", "")
    if "interop" in read(os.path.join(repo, ".gitignore")):
        raise Failure("an embedded interop assembly was gitignored", "")

    # CI: FeatureLib gone, the interop assembly committed.
    shutil.copytree(repo, ci, ignore=shutil.ignore_patterns("bin", "obj", "lib"))
    run(["dotnet", "build", os.path.join(ci, "Consumer.csproj"), "-c", "Release", "-nologo", "-v", "q", "-p:MinRefAutoRegenerate=false"])
    built = lambda r: os.path.join(r, "bin", "Release", "net472", "Consumer.dll")
    code, out = run(["dotnet", MINREF, "verify", built(repo), built(ci)], check=False)
    if code != 0:
        raise Failure("CI build differs", out)
    return out.strip().splitlines()[-1]

MERGED_CONSUMER = """<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>netstandard2.0</TargetFramework>
    <AssemblyName>Consumer</AssemblyName>
    <PathMap>$(MSBuildProjectDirectory)=/src</PathMap>
    <NoWarn>$(NoWarn);CS0436</NoWarn>
  </PropertyGroup>
  <ItemGroup>
    <Reference Include="FeatureLib" HintPath="lib\\FeatureLib.dll" Private="false" />
    <Reference Include="Merged" HintPath="lib\\Merged.dll" />
    <!-- merged-src/Json.cs is compiled in (the SDK's default items): what ILRepack leaves behind - the
         library's types inside the output, and no reference to it. -->
  </ItemGroup>
</Project>
"""


def merged(work):
    """A library merged into the output (ILRepack): the output defines its types and no longer references it.
    It ships inside the output, so init must keep it real and committed."""
    base, repo, _ = scenario(work, "merged")
    lib = os.path.join(repo, "lib")

    build_lib(os.path.join(base, "featurelib"), "netstandard2.0", "7.3", 7, "modern", "1.2.3.4", lib)
    source = "namespace Merged { public static class Json { public static string Write(object o) => \"{}\"; } }\n"
    library = os.path.join(base, "merged-lib")
    os.makedirs(library)
    write(os.path.join(library, "Merged.csproj"), '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>netstandard2.0</TargetFramework></PropertyGroup></Project>\n')
    write(os.path.join(library, "Json.cs"), source)
    run(["dotnet", "build", os.path.join(library, "Merged.csproj"), "-c", "Release", "-nologo", "-v", "q", "-o", lib])

    os.makedirs(os.path.join(repo, "merged-src"))
    write(os.path.join(repo, "merged-src", "Json.cs"), source)
    write(os.path.join(repo, "Consumer.csproj"), MERGED_CONSUMER)
    write(os.path.join(repo, "Uses.cs"), "public static class Uses { public static string Run() => Merged.Json.Write(new FeatureLib.Derived()); }\n")

    code, out = run(["dotnet", MINREF, "init"], cwd=repo, check=False)
    if code != 0 or "merged into a build output" not in out or "Merged" not in out.split("merged into a build output", 1)[1].split("\n")[0]:
        raise Failure("init did not recognise the merged library", out)
    ignored = read(os.path.join(repo, ".gitignore"))
    if "Merged" in ignored or os.path.exists(os.path.join(repo, "Stubs", "Merged.dll")):
        raise Failure("the merged library was stubbed or untracked", ignored)
    return [l for l in out.splitlines() if l.startswith("OK:")][-1]

PUBLICIZER_CONSUMER = """<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net472</TargetFramework>
    <AssemblyName>Consumer</AssemblyName>
    <PathMap>$(MSBuildProjectDirectory)=/src</PathMap>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="Krafs.Publicizer" Version="2.3.2" PrivateAssets="all" />
    <Reference Include="FeatureLib" HintPath="{hint}" Private="false" />
    <Publicize Include="FeatureLib" />
  </ItemGroup>
</Project>
"""


def publicizer(work):
    """Krafs.Publicizer on a HintPath reference: in stub mode it publicizes the stub, which must keep the
    private members read - and be found by its file name, versioned or not."""
    base, repo, ci = scenario(work, "publicizer")

    # Two consumers on two versions, so the stubs are versioned (FeatureLib.1.0.0.0.dll).
    for tag in ("v1", "v2"):
        build_lib(os.path.join(base, "featurelib-" + tag), "netstandard2.0", "7.3", 7, "modern",
                  tag[1] + ".0.0.0", os.path.join(repo, "lib", tag))
        consumer = os.path.join(repo, tag.upper())
        os.makedirs(consumer)
        write(os.path.join(consumer, "Consumer.csproj"), PUBLICIZER_CONSUMER.format(hint="..\\lib\\" + tag + "\\FeatureLib.dll"))
        write(os.path.join(consumer, "Uses.cs"),
              "public static class Uses { public static string Run() => "
              "new FeatureLib.Secretive().hidden + FeatureLib.Secretive.Whisper() + (FeatureLib.Secretive.Mask & 3); }\n")

    init(repo)
    listing = read(os.path.join(repo, "Stubs", "FeatureLib.1.0.0.0", "FeatureLib.api.txt"))
    if "hidden" not in listing or "Whisper" not in listing or "Unused" in listing:
        raise Failure("the stub does not keep exactly the private members read", listing)

    return ci_verify(repo, ci, [(os.path.join("V1", "Consumer.csproj"), "net472"),
                                (os.path.join("V2", "Consumer.csproj"), "net472")])

def vb(work):
    """A VB.NET consumer: init finds .vbproj, and VB compiles the same against the stub."""
    base, repo, ci = scenario(work, "vb")

    build_lib(os.path.join(base, "featurelib"), "netstandard2.0", "7.3", 7, "modern", "1.2.3.4", os.path.join(repo, "lib"))
    shutil.copytree(os.path.join(TESTS, "VBConsumer"), repo, dirs_exist_ok=True, ignore=shutil.ignore_patterns("bin", "obj"))
    write(os.path.join(repo, "VBConsumer.vbproj"), VBASIC)

    init(repo)
    return ci_verify(repo, ci, [("VBConsumer.vbproj", "net8.0")])


def alias(work):
    """extern alias on a path reference: the stub must carry the alias, or fl:: does not resolve."""
    base, repo, ci = scenario(work, "alias")

    build_lib(os.path.join(base, "featurelib"), "netstandard2.0", "7.3", 7, "modern", "1.2.3.4", os.path.join(repo, "lib"))
    os.makedirs(repo, exist_ok=True)
    write(os.path.join(repo, "Consumer.csproj"), ALIAS_CONSUMER)
    write(os.path.join(repo, "Uses.cs"),
          "extern alias fl;\nusing fl::FeatureLib;\n"
          "public static class Uses { public static int Run() => new Derived().Abstract() + fl::FeatureLib.Constants.Answer; }\n")

    init(repo)
    return ci_verify(repo, ci, [("Consumer.csproj", "netstandard2.0")])

def strong_name(work):
    """An old-style Include - the full assembly name - with SpecificVersion: the stub must match it exactly."""
    base, repo, ci = scenario(work, "strong-name")

    build_lib(os.path.join(base, "featurelib"), "netstandard2.0", "7.3", 7, "modern", "1.2.3.4", os.path.join(repo, "lib"))
    write_consumer(repo, "netstandard2.0", "7.3", 7, "modern", "lib\\FeatureLib.dll")
    replace_in(os.path.join(repo, "Consumer.csproj"), 'Include="FeatureLib"',
               'Include="FeatureLib, Version=1.2.3.4, Culture=neutral, PublicKeyToken=null" SpecificVersion="true"')

    init(repo)
    return ci_verify(repo, ci, [("Consumer.csproj", "netstandard2.0")])


def directory_build(work, file, nested=False):
    """The reference lives in a Directory.Build.props or .targets, not in the project: shared by every
    project below it. .targets is imported after the project body - and after MinRef.props. Nested: the
    Directory.Build file only imports build/References.targets, which defines it."""
    name = "directory-" + file.split(".")[-1] + ("-nested" if nested else "")
    base, repo, ci = scenario(work, name)

    build_lib(os.path.join(base, "featurelib"), "netstandard2.0", "7.3", 7, "modern", "1.2.3.4", os.path.join(repo, "lib"))
    write_consumer(os.path.join(repo, "Consumer"), "netstandard2.0", "7.3", 7, "modern", "unused")
    replace_in(os.path.join(repo, "Consumer", "Consumer.csproj"),
               '    <Reference Include="FeatureLib" HintPath="unused" Private="false" />\n', "")
    defining = os.path.join(repo, "build", "References.targets") if nested else os.path.join(repo, file)
    os.makedirs(os.path.dirname(defining), exist_ok=True)
    write(defining,
          '<Project>\n  <ItemGroup>\n'
          '    <Reference Include="FeatureLib" HintPath="$(MSBuildThisFileDirectory)' + ("..\\" if nested else "") +
          'lib\\FeatureLib.dll" Private="false" />\n'
          '  </ItemGroup>\n</Project>\n')
    if nested:
        write(os.path.join(repo, file), '<Project>\n  <Import Project="build\\References.targets" />\n</Project>\n')

    init(repo)
    return ci_verify(repo, ci, [(os.path.join("Consumer", "Consumer.csproj"), "netstandard2.0")])


def directory_targets_outside(work):
    """The reference is defined in a Directory.Build.targets above the repository (one folder of several
    repositories), so imported after the project body from outside it. init must not edit that file: it
    has to fail - naming the real file - rather than verify a stub build that compiled against it. (A
    file outside imported by an in-repo Directory.Build.targets works: the import goes after it there.)"""
    base, repo, _ = scenario(work, "directory-targets-outside")

    build_lib(os.path.join(base, "featurelib"), "netstandard2.0", "7.3", 7, "modern", "1.2.3.4", os.path.join(repo, "lib"))
    write_consumer(os.path.join(repo, "Consumer"), "netstandard2.0", "7.3", 7, "modern", "unused")
    replace_in(os.path.join(repo, "Consumer", "Consumer.csproj"),
               '    <Reference Include="FeatureLib" HintPath="unused" Private="false" />\n', "")
    write(os.path.join(base, "Directory.Build.targets"),
          '<Project>\n  <ItemGroup>\n'
          '    <Reference Include="FeatureLib" HintPath="$(MSBuildThisFileDirectory)repo\\lib\\FeatureLib.dll" Private="false" />\n'
          '  </ItemGroup>\n</Project>\n')

    code, out = run(["dotnet", MINREF, "init"], cwd=repo, check=False)
    if code == 0 or "still references" not in out or "FeatureLib.dll" not in out:
        raise Failure("init did not refuse a reference defined outside the repository", out)
    return [l for l in out.splitlines() if "still references" in l][0].strip()[:100]


def library(work):
    """A library that is compiled against FeatureLib but never stubbed - a NuGet package, say;
    here an --exclude'd one. Calling its Do(1) makes the compiler load
    FeatureLib.OnlyForOverload to rule out Do(OnlyForOverload); the consumer's IL never names it."""
    base, repo, ci = scenario(work, "library")
    lib, vendor = os.path.join(repo, "lib"), os.path.join(repo, "vendor")

    build_lib(os.path.join(base, "featurelib"), "netstandard2.0", "7.3", 7, "modern", "1.2.3.4", lib)
    helper = os.path.join(base, "helper")
    os.makedirs(helper)
    write(os.path.join(helper, "Helper.csproj"),
          '<Project Sdk="Microsoft.NET.Sdk">\n  <PropertyGroup><TargetFramework>netstandard2.0</TargetFramework></PropertyGroup>\n'
          f'  <ItemGroup><Reference Include="FeatureLib" HintPath="{os.path.join(lib, "FeatureLib.dll")}" Private="false" /></ItemGroup>\n'
          '</Project>\n')
    write(os.path.join(helper, "Helper.cs"),
          "public static class Helper\n{\n    public static int Do(int value) => value;\n"
          "    public static int Do(FeatureLib.OnlyForOverload value) => 0;\n}\n")
    run(["dotnet", "build", os.path.join(helper, "Helper.csproj"), "-c", "Release", "-nologo", "-v", "q", "-o", vendor])
    os.remove(os.path.join(vendor, "FeatureLib.dll")) if os.path.exists(os.path.join(vendor, "FeatureLib.dll")) else None

    write(os.path.join(repo, "Consumer.csproj"),
          '<Project Sdk="Microsoft.NET.Sdk">\n  <PropertyGroup>\n    <TargetFramework>netstandard2.0</TargetFramework>\n'
          '    <PathMap>$(MSBuildProjectDirectory)=/src</PathMap>\n  </PropertyGroup>\n  <ItemGroup>\n'
          '    <Reference Include="FeatureLib" HintPath="lib\\FeatureLib.dll" Private="false" />\n'
          '    <Reference Include="Helper" HintPath="vendor\\Helper.dll" Private="false" />\n  </ItemGroup>\n</Project>\n')
    write(os.path.join(repo, "Uses.cs"), "public static class Uses { public static int Run() => Helper.Do(1) + new FeatureLib.Derived().Abstract(); }\n")

    init(repo, "--exclude", "Helper")
    listing = read(os.path.join(repo, "Stubs", "FeatureLib.api.txt"))
    if "OnlyForOverload" not in listing:
        raise Failure("the stub lacks the type Helper's overload names", listing)
    return ci_verify(repo, ci, [("Consumer.csproj", "netstandard2.0")])


def submodule(work):
    """A project in a git submodule - another repository - compiles against the parent's lib/FeatureLib.dll.
    init must not edit its files (the parent cannot commit them), must still switch the parent's own
    project, and must warn that CI can no longer build the submodule once FeatureLib is untracked."""
    base, repo, _ = scenario(work, "submodule")
    shared = os.path.join(base, "shared-origin")
    git = ["git", "-c", "user.name=t", "-c", "user.email=t@t", "-c", "protocol.file.allow=always"]

    os.makedirs(shared)
    write(os.path.join(shared, "Shared.csproj"),
          '<Project Sdk="Microsoft.NET.Sdk">\n  <PropertyGroup><TargetFramework>netstandard2.0</TargetFramework></PropertyGroup>\n'
          '  <ItemGroup><Reference Include="FeatureLib" HintPath="..\\lib\\FeatureLib.dll" Private="false" /></ItemGroup>\n'
          '</Project>\n')
    write(os.path.join(shared, "Shared.cs"), "public static class Shared { public static int Value() => new FeatureLib.Derived().Abstract(); }\n")
    run(["git", "init", "-q", shared])
    run(git + ["-C", shared, "add", "-A"])
    run(git + ["-C", shared, "commit", "-qm", "shared"])

    os.makedirs(repo)
    run(["git", "init", "-q", repo])
    build_lib(os.path.join(base, "featurelib"), "netstandard2.0", "7.3", 7, "modern", "1.2.3.4", os.path.join(repo, "lib"))
    run(git + ["-C", repo, "submodule", "add", "-q", shared, "Shared"])
    # In its own folder: at the root, the SDK's default items would compile the submodule's sources too.
    os.makedirs(os.path.join(repo, "Consumer"))
    write(os.path.join(repo, "Consumer", "Consumer.csproj"),
          '<Project Sdk="Microsoft.NET.Sdk">\n  <PropertyGroup><TargetFramework>netstandard2.0</TargetFramework></PropertyGroup>\n'
          '  <ItemGroup>\n    <Reference Include="FeatureLib" HintPath="..\\lib\\FeatureLib.dll" Private="false" />\n'
          '    <ProjectReference Include="..\\Shared\\Shared.csproj" />\n  </ItemGroup>\n</Project>\n')
    write(os.path.join(repo, "Consumer", "Uses.cs"), "public static class Uses { public static int Run() => Shared.Value() + new FeatureLib.Derived().Value; }\n")

    code, out = run(["dotnet", MINREF, "init"], cwd=repo, check=False)
    if code != 0:
        raise Failure("init failed", out)
    # Tracked files only: building leaves bin/ and obj/ there, untracked (it has no .gitignore).
    _, changed = run(["git", "-C", os.path.join(repo, "Shared"), "status", "--porcelain", "--untracked-files=no"], check=False)
    if changed.strip():
        raise Failure("init edited files in the submodule", changed + out)
    if "Left as they are" not in out or "--exclude FeatureLib" not in out:
        raise Failure("init did not warn about the submodule needing FeatureLib", out)
    return [l for l in out.splitlines() if l.startswith("OK:")][-1]


DIRTY_CONSUMER = """<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>netstandard2.0</TargetFramework>
    <AssemblyName>Consumer</AssemblyName>
    <PathMap>$(MSBuildProjectDirectory)=/src</PathMap>
  </PropertyGroup>
  <ItemGroup>
    <Reference Include="FeatureLib" HintPath="lib\\\\FeatureLib.dll" Private="false" />
  </ItemGroup>
  <!-- What GitInfo does: the working tree's state, compiled in. -->
  <Target Name="StampDirty" BeforeTargets="CoreCompile">
    <Exec Command="git status --porcelain" ConsoleToMSBuild="true" StandardOutputImportance="low">
      <Output TaskParameter="ConsoleOutput" PropertyName="_Porcelain" />
    </Exec>
    <WriteLinesToFile File="$(IntermediateOutputPath)Stamp.cs" Overwrite="true" WriteOnlyWhenDifferent="true"
                      Lines="public static class Stamp { public const bool Dirty = $([MSBuild]::ValueOrDefault('$(_Porcelain)', '').Length) != 0%3B }" />
    <ItemGroup><Compile Include="$(IntermediateOutputPath)Stamp.cs" /></ItemGroup>
  </Target>
</Project>
"""


def dirty(work):
    """The build stamps whether the working tree is dirty (as GitInfo's IsDirty does). The real
    baseline is built on a clean tree, the stub build after init's edits: the outputs differ in that alone,
    and init must compare against a real build made after its edits too."""
    base, repo, ci = scenario(work, "dirty")
    git = ["git", "-c", "user.name=t", "-c", "user.email=t@t"]

    build_lib(os.path.join(base, "featurelib"), "netstandard2.0", "7.3", 7, "modern", "1.2.3.4", os.path.join(repo, "lib"))
    write(os.path.join(repo, "Consumer.csproj"), DIRTY_CONSUMER)
    write(os.path.join(repo, "Uses.cs"), "public static class Uses { public static int Run() => (Stamp.Dirty ? 1 : 0) + new FeatureLib.Derived().Abstract(); }\n")
    write(os.path.join(repo, ".gitignore"), "bin/\nobj/\n")
    run(["git", "init", "-q", repo])
    run(git + ["-C", repo, "add", "-A"])
    run(git + ["-C", repo, "commit", "-qm", "clean"])

    init(repo)
    return "init verified a build stamped clean against one stamped dirty"


def deploy(work):
    """A deploy step that skips builds MinRef starts (MinRefBuild): init's builds copy nothing into the
    'game', while the project's own build still does."""
    base, repo, ci = scenario(work, "deploy")
    game = os.path.join(base, "game")

    build_lib(os.path.join(base, "featurelib"), "netstandard2.0", "7.3", 7, "modern", "1.2.3.4", os.path.join(repo, "lib"))
    write_consumer(repo, "netstandard2.0", "7.3", 7, "modern", "lib\\FeatureLib.dll")
    write(os.path.join(repo, "Directory.Build.targets"),
          '<Project>\n  <PropertyGroup><DeployDir>' + game + '</DeployDir></PropertyGroup>\n'
          '  <Target Name="Deploy" AfterTargets="Build" Condition="\'$(DeployDir)\' != \'\' And \'$(MinRefBuild)\' != \'true\'">\n'
          '    <Copy SourceFiles="$(TargetPath)" DestinationFolder="$(DeployDir)" />\n'
          '  </Target>\n</Project>\n')

    init(repo)
    if os.path.exists(game):
        raise Failure("a build init started ran the deploy step", ", ".join(os.listdir(game)))

    run(["dotnet", "build", os.path.join(repo, "Consumer.csproj"), "-c", "Release", "-nologo", "-v", "q",
         "-p:MinRefAutoRegenerate=false"])
    if not os.path.exists(os.path.join(game, "Consumer.dll")):
        raise Failure("the project's own build no longer deploys", "")

    return ci_verify(repo, ci, [("Consumer.csproj", "netstandard2.0")])


def unset_property(work):
    """A HintPath built from a property this machine does not set: init must name the HintPath rather
    than report nothing to stub."""
    _, repo, _ = scenario(work, "unset-property")
    write_consumer(repo, "netstandard2.0", "7.3", 7, "modern", "$(GameDir)\\Managed\\FeatureLib.dll")

    code, out = run(["dotnet", MINREF, "init"], cwd=repo, check=False)
    if code == 0 or "FeatureLib: $(GameDir)\\Managed\\FeatureLib.dll" not in out:
        raise Failure("init did not name the HintPath that points nowhere", out)
    return [l for l in out.splitlines() if "$(GameDir)" in l][0].strip()


def csproj_user(work):
    """The game path set in the project's .csproj.user, which MSBuild reads after MinRef.props: the
    real assemblies must still be found, and CI - without the .user file - builds against the stubs."""
    base, repo, ci = scenario(work, "csproj-user")
    game = os.path.join(base, "game")

    build_lib(os.path.join(base, "featurelib"), "netstandard2.0", "7.3", 7, "modern", "1.2.3.4", game)
    write_consumer(repo, "netstandard2.0", "7.3", 7, "modern", "$(GameDir)\\FeatureLib.dll")
    write(os.path.join(repo, "Consumer.csproj.user"),
          "<Project>\n  <PropertyGroup><GameDir>" + game + "</GameDir></PropertyGroup>\n</Project>\n")

    init(repo)
    return ci_verify(repo, ci, [("Consumer.csproj", "netstandard2.0")], ignore=("*.user",))


def scenario(work, name):
    """A fresh directory for one scenario: its base, the repository in it, and the CI copy to make."""
    base = os.path.join(work, name)
    remove_tree(base)
    return base, os.path.join(base, "repo"), os.path.join(base, "ci")


def remove_tree(path):
    """shutil.rmtree, through git's read-only object files (Windows refuses to delete those)."""
    def writable(function, target, _):
        os.chmod(target, stat.S_IWRITE)
        function(target)
    if os.path.exists(path):
        shutil.rmtree(path, onerror=writable)


def read(path):
    with open(path, encoding="utf-8") as f:
        return f.read()


def write(path, text):
    with open(path, "w", encoding="utf-8") as f:
        f.write(text)


def replace_in(path, old, new):
    text = read(path)
    if old not in text:
        raise Failure(f"{path} has no {old!r}", text)
    write(path, text.replace(old, new))


def build_lib(source, tfm, lang, level, runtime, version, output, assembly="FeatureLib"):
    shutil.copytree(os.path.join(TESTS, "FeatureLib"), source, ignore=shutil.ignore_patterns("bin", "obj"))
    project = os.path.join(source, "FeatureLib.csproj")
    text = read(project)
    # Written into the copy rather than passed as -p: a global TargetFramework confuses implicit restore.
    text = text.replace("<TargetFramework>netstandard2.0</TargetFramework>", f"<TargetFramework>{tfm}</TargetFramework>")
    text = text.replace("<FeatureLevel>7</FeatureLevel>", f"<FeatureLevel>{level}</FeatureLevel><LangVersion>{lang}</LangVersion>")
    text = text.replace("<Runtime>modern</Runtime>", f"<Runtime>{runtime}</Runtime>")
    text = text.replace("<AssemblyVersion>1.2.3.4</AssemblyVersion>",
                        f"<AssemblyVersion>{version}</AssemblyVersion><AssemblyName>{assembly}</AssemblyName>")
    write(project, text)
    run(["dotnet", "build", project, "-c", "Release", "-nologo", "-v", "q", "-o", output])


def write_consumer(directory, tfm, lang, level, runtime, hint):
    shutil.copytree(os.path.join(TESTS, "Consumer"), directory, dirs_exist_ok=True, ignore=shutil.ignore_patterns("bin", "obj"))
    removes = "\n".join(f'    <Compile Remove="V{v}/**" />' for v in range(level + 1, 15))
    write(os.path.join(directory, "Consumer.csproj"), CONSUMER.format(tfm=tfm, lang=lang, removes=removes, runtime=runtime, hint=hint))


def init(repo, *args):
    """Builds, generates, builds against the stubs alone and verifies."""
    code, out = run(["dotnet", MINREF, "init", *args], cwd=repo, check=False)
    if code != 0:
        raise Failure("init failed", out)


def ci_verify(repo, ci, projects, ignore=()):
    """The committed tree without the real DLLs, built as CI would, verified against the real builds."""
    shutil.copytree(repo, ci, ignore=shutil.ignore_patterns("bin", "obj", "lib", *ignore))
    last = None
    for project, tfm in projects:
        run(["dotnet", "build", os.path.join(ci, project), "-c", "Release", "-nologo", "-v", "q",
             "-p:MinRefAutoRegenerate=false"])
        built = lambda r: os.path.join(r, os.path.dirname(project), "bin", "Release", tfm, "Consumer.dll")
        code, out = run(["dotnet", MINREF, "verify", built(repo), built(ci)], check=False)
        if code != 0:
            raise Failure(f"CI build of {project} differs", out)
        last = out.strip().splitlines()[-1]
    return last


def main():
    wanted = set(sys.argv[1:])
    run(["dotnet", "build", os.path.join(ROOT, "src", "MinRef", "MinRef.csproj"), "-c", "Release", "-nologo", "-v", "q"])
    work = os.path.join(tempfile.gettempdir(), "minref-tests")
    print(f"work directory: {work}", flush=True)

    jobs = {e[0]: lambda e=e: entry(work, *e) for e in ENTRIES}
    jobs.update({
        "two-versions": lambda: two_versions(work),
        "keep-suggestion": lambda: keep_suggestion(work),
        "fsharp": lambda: fsharp(work),
        "vendor-named": lambda: vendor_named(work),
        "xaml": lambda: xaml(work),
        "facade": lambda: facade(work),
        "copy-local": lambda: copy_local(work),
        "msbuild": lambda: msbuild(work),
        "nopia": lambda: nopia(work),
        "merged": lambda: merged(work),
        "publicizer": lambda: publicizer(work),
        "vb": lambda: vb(work),
        "alias": lambda: alias(work),
        "strong-name": lambda: strong_name(work),
        "directory-props": lambda: directory_build(work, "Directory.Build.props"),
        "directory-targets": lambda: directory_build(work, "Directory.Build.targets"),
        "directory-targets-nested": lambda: directory_build(work, "Directory.Build.targets", nested=True),
        "directory-targets-outside": lambda: directory_targets_outside(work),
        "library": lambda: library(work),
        "submodule": lambda: submodule(work),
        "dirty": lambda: dirty(work),
        "deploy": lambda: deploy(work),
        "unset-property": lambda: unset_property(work),
        "csproj-user": lambda: csproj_user(work),
    })

    unknown = wanted - jobs.keys()
    if unknown:
        sys.exit("no such entry: " + ", ".join(sorted(unknown)))

    failed = []
    for name, job in jobs.items():
        if wanted and name not in wanted:
            continue
        try:
            print(f"PASS {name}: {job()}", flush=True)
        except Skip as skip:
            print(f"SKIP {name}: {skip}", flush=True)
        except Failure as failure:
            failed.append(name)
            print(f"FAIL {name}: {failure}", flush=True)
            print("\n".join("    " + line for line in failure.output.splitlines()[-60:]), flush=True)

    print(f"\n{len(failed)} failed" if failed else "\nall passed")
    sys.exit(1 if failed else 0)


if __name__ == "__main__":
    main()
