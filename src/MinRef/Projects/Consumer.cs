namespace MinRef.Projects;

/// <summary>One consumer project at one target framework, as MSBuild evaluates it.</summary>
internal sealed class Consumer
{
    public required string Project { get; init; }
    public required string Framework { get; init; }
    public required bool MultiTargeted { get; init; }

    /// <summary>The Release build's output.</summary>
    public required string TargetPath { get; init; }

    /// <summary>The Debug build's output, read as well; null when Debug does not build.</summary>
    public string? DebugTargetPath { get; set; }

    /// <summary>Debug was built into a scratch directory: in place it would overwrite the Release output.</summary>
    public bool DebugInScratch { get; set; }

    /// <summary>The references a build without the real files loses: referenced by path, outside any package.</summary>
    public List<StubbedReference> References { get; } = [];

    /// <summary>HintPath references into a restored packages folder: CI restores them, so they are never stubbed.</summary>
    public List<string> FromPackages { get; } = [];

    /// <summary>HintPath references whose file does not exist, as "Identity: HintPath as written".</summary>
    public List<string> Missing { get; } = [];

    /// <summary>Every assembly it was compiled against (ReferencePath), known after a build.</summary>
    public List<string> Compiled { get; set; } = [];

    /// <summary>Where its references were found - packages and the framework - to resolve from, never to trim.</summary>
    public List<string> SearchDirectories { get; set; } = [];

    /// <summary>
    /// Files the build ships - embedded resources, items copied to the output. A reference among
    /// them is still stubbed for compiling, but stays committed.
    /// </summary>
    public HashSet<string> Shipped { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// References the real build copies into its output (Private is not false). Against the stubs
    /// nothing is copied, so a release that bundles one would lose it in CI.
    /// </summary>
    public HashSet<string> CopyLocal { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Selects this framework when the project builds several.</summary>
    public string[] FrameworkArgs => MultiTargeted ? ["-p:TargetFramework=" + Framework] : [];

    /// <summary>The outputs built so far, Release then Debug.</summary>
    public IEnumerable<string> Outputs => DebugTargetPath == null ? [TargetPath] : [TargetPath, DebugTargetPath];
}
