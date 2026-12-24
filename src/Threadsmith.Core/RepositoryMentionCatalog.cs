namespace Threadsmith.Core;

using System.Collections.Immutable;

/// <summary>Background activity for the interactive repository mention catalog.</summary>
public enum MentionCatalogStatus
{
    /// <summary>No active repository is bound.</summary>
    None,

    /// <summary>Preparing the first inventory and available declarations.</summary>
    Building,

    /// <summary>Reconciling an existing inventory or updating semantic coverage.</summary>
    Refreshing,

    /// <summary>Published the inventory and available semantic coverage.</summary>
    UpToDate,

    /// <summary>The last attempt could not complete.</summary>
    Degraded,
}

/// <summary>One immutable repository publication. File paths are relative to the repository root.</summary>
public sealed record RepositoryMentionCatalog(ImmutableArray<string> Files, ImmutableArray<MentionType> Types);

/// <summary>A source type and its own declared methods across all admitted partial declarations.</summary>
public sealed record MentionType(
    string Name,
    string QualifiedName,
    string Path,
    string Project,
    ImmutableArray<MentionMethod> Methods);

/// <summary>A method name and its insertion-ready signature, including parameters but not the containing type.</summary>
public sealed record MentionMethod(string Name, string Signature);
