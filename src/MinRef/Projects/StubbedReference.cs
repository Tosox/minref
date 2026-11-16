namespace MinRef.Projects;

/// <summary>One reference the stubs stand in for, as MinRef.props needs to know it.</summary>
internal sealed class StubbedReference
{
    /// <summary>The Reference item's Include: an assembly name, or the file's path.</summary>
    public required string Identity { get; init; }

    /// <summary>The assembly name inside the file.</summary>
    public required string Assembly { get; init; }

    public required Version Version { get; init; }

    /// <summary>Full path of the real assembly on this machine.</summary>
    public required string File { get; init; }

    /// <summary>An MSBuild expression for the real file, valid in any consumer.</summary>
    public required string Probe { get; init; }

    /// <summary>The Include is a path (`..\lib\*.dll`): it cannot be repointed, only replaced.</summary>
    public required bool IsPath { get; init; }

    /// <summary>The project it is referenced from, relative to the stubs directory.</summary>
    public required string Project { get; init; }

    /// <summary>The metadata carried over to the stub (see <see cref="PropsWriter.CarriedMetadata"/>).</summary>
    public required Dictionary<string, string> Metadata { get; init; }

    /// <summary>The target framework when the project builds several - each may reference another version.</summary>
    public string? Framework { get; init; }

    /// <summary>The stub's path relative to the stubs directory; null when nothing in the assembly is used.</summary>
    public string? Stub { get; set; }
}
