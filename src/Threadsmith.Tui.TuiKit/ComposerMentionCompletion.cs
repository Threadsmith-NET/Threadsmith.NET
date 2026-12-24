namespace Threadsmith.Tui.TuiKit;

using Threadsmith.Core;
using Threadsmith.Interaction.Contracts;

/// <summary>Captures the exact draft and catalog used to show mention results.</summary>
internal sealed record ComposerMentionTarget(
    ComposerBuffer Buffer,
    int Revision,
    int Caret,
    int Anchor,
    long InputEpoch,
    int Start,
    int End,
    string Query,
    RepositoryMentionCatalog Catalog);

/// <summary>Separates a safe display label from the plain text to insert.</summary>
internal sealed record ComposerMentionSuggestion(string Label, string Text, string? TypeName);

/// <summary>Filters immutable repository data without I/O or compiler queries.</summary>
internal static class ComposerMentionCompletion
{
    private const int _maximumResults = 6;

    /// <summary>Finds the mention token at the caret in an unselected conversation draft.</summary>
    internal static ComposerMentionTarget? Capture(
        ComposerBuffer buffer,
        ComposerPurpose purpose,
        long inputEpoch,
        RepositoryMentionCatalog? catalog)
    {
        // Require an editable token and an available immutable publication.
        ArgumentNullException.ThrowIfNull(buffer);
        if (catalog is null || purpose != ComposerPurpose.Conversation || buffer.Caret != buffer.Anchor || buffer.Caret == 0)
        {
            return null;
        }

        // Scan only the current token. An embedded @, as in an email address, is not a trigger.
        var text = buffer.Text;
        var start = buffer.Caret;
        while (start > 0 && !IsBoundary(text[start - 1]))
        {
            start--;
        }

        if (start == buffer.Caret || text[start] != '@' || text.AsSpan(start + 1, buffer.Caret - start - 1).Contains('@'))
        {
            return null;
        }

        // Capture the complete token so insertion also replaces the part after the caret.
        var end = buffer.Caret;
        while (end < text.Length && !IsBoundary(text[end]))
        {
            end++;
        }

        return new(buffer, buffer.Revision, buffer.Caret, buffer.Anchor, inputEpoch, start, end, text[(start + 1)..buffer.Caret], catalog);
    }

    /// <summary>Returns at most six ranked results with fixed ordinal tie ordering.</summary>
    internal static IReadOnlyList<ComposerMentionSuggestion> Suggest(ComposerMentionTarget target)
    {
        // Retain only the best six candidates, not a sorted copy of the catalog.
        ArgumentNullException.ThrowIfNull(target);
        var best = new List<Candidate>(_maximumResults);
        var query = target.Query;
        foreach (var path in target.Catalog.Files)
        {
            var name = path.AsSpan()[(path.AsSpan().LastIndexOfAny('/', '\\') + 1)..];
            var rank = Math.Min(Rank(path, query), Rank(name, query));
            AddCandidate(best, new(rank, path, string.Empty, string.Empty, "file"));
        }

        // A period can select a type's declared methods and still match a file name.
        var dot = query.LastIndexOf('.');
        var owner = dot > 0 ? query[..dot] : string.Empty;
        var member = dot > 0 ? query[(dot + 1)..] : string.Empty;
        foreach (var type in target.Catalog.Types)
        {
            var rank = Math.Min(Rank(type.Name, query), Rank(type.QualifiedName, query));
            AddCandidate(best, new(rank, type.QualifiedName, type.Path, type.Project, "type", type.QualifiedName.Length, type.Name));
            if (dot <= 0 || (!string.Equals(type.Name, owner, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(type.QualifiedName, owner, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            foreach (var method in type.Methods)
            {
                rank = Rank(method.Name, member);
                if (rank < 3)
                {
                    AddCandidate(best, new(rank, type.QualifiedName + "." + method.Signature, type.Path, type.Project, "method", type.QualifiedName.Length));
                }
            }
        }

        // Add safe display labels only for the retained rows.
        return best.Select(candidate => ToSuggestion(candidate, best)).ToArray();
    }

    /// <summary>Rejects stale destinations and applies one normal buffer edit.</summary>
    internal static bool TryApply(
        ComposerMentionTarget target,
        ComposerBuffer buffer,
        ComposerPurpose purpose,
        long inputEpoch,
        RepositoryMentionCatalog? catalog,
        ComposerMentionSuggestion suggestion,
        bool continueType = false)
    {
        // Catalog records have value equality, but acceptance requires the exact publication object.
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(suggestion);
        if (!ReferenceEquals(target.Catalog, catalog)
            || target != Capture(buffer, purpose, inputEpoch, catalog)
            || !Suggest(target).Contains(suggestion))
        {
            return false;
        }

        // Keep the trigger for member lookup. Qualify ambiguous names when the display fits one token.
        var replacement = suggestion.Text;
        if (continueType)
        {
            if (suggestion.TypeName is not { } name)
            {
                return false;
            }

            var ambiguous = target.Catalog.Types.Any(type => string.Equals(type.Name, name, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(type.QualifiedName, suggestion.Text, StringComparison.Ordinal));
            replacement = "@" + (ambiguous && !suggestion.Text.Contains('@') && !suggestion.Text.Any(IsBoundary) ? suggestion.Text : name);
        }

        buffer.ReplaceRange(target.Start, target.End, replacement);
        return true;
    }

    private static bool IsBoundary(char character)
    {
        return char.IsWhiteSpace(character) || char.IsControl(character)
            || character is '(' or ')' or '[' or ']' or '{' or '}' or '"' or '\'' or '`' or ',' or ';';
    }

    private static int Rank(ReadOnlySpan<char> value, ReadOnlySpan<char> query)
    {
        // Exact matches precede all partial matches.
        if (value.Equals(query, StringComparison.OrdinalIgnoreCase))
        {
            return 0;
        }

        // Prefix matches precede substring matches; three means no match.
        if (value.StartsWith(query, StringComparison.OrdinalIgnoreCase))
        {
            return 1;
        }

        return value.Contains(query, StringComparison.OrdinalIgnoreCase) ? 2 : 3;
    }

    private static ComposerMentionSuggestion ToSuggestion(Candidate candidate, List<Candidate> visible)
    {
        // Shorten only the declaring type, never a file path or dots inside a method signature.
        var type = candidate.Text.AsSpan(0, candidate.TypeLength);
        var start = type.LastIndexOf('.') + 1;
        while (start > 0 && HasMatchingSuffix(candidate, start, visible))
        {
            start = type[..(start - 1)].LastIndexOf('.') + 1;
        }

        // Keep project and path context even when multiple projects declare the same qualified name.
        var context = candidate.Path.Length == 0 ? string.Empty : " — " + candidate.Project + " · " + candidate.Path;
        var label = TranscriptView.Safe(candidate.Text[start..] + " [" + candidate.Kind + "]" + context).ReplaceLineEndings(" ");
        return new(label, candidate.Text, candidate.TypeName);
    }

    private static bool HasMatchingSuffix(Candidate candidate, int start, List<Candidate> visible)
    {
        // Compare whole components, including the signature so distinct overloads need no extra prefix.
        var suffix = candidate.Text.AsSpan(start);
        foreach (var other in visible)
        {
            if (other.Kind != candidate.Kind || other.Text == candidate.Text)
            {
                continue;
            }

            // A shorter name can itself be the entire suffix of a more qualified one.
            var offset = other.Text.Length - suffix.Length;
            if ((offset == 0 || (offset > 0 && other.Text[offset - 1] == '.'))
                && other.Text.AsSpan(offset).SequenceEqual(suffix))
            {
                return true;
            }
        }

        return false;
    }

    private static void AddCandidate(List<Candidate> best, Candidate candidate)
    {
        // Insert into a fixed-size ordered list; scan work is linear in the catalog size.
        if (candidate.Score >= 3)
        {
            return;
        }

        var index = best.BinarySearch(candidate, CandidateComparer.Instance);
        if (index >= 0)
        {
            return;
        }

        // Discard candidates outside the visible result limit.
        index = ~index;
        if (index < _maximumResults)
        {
            best.Insert(index, candidate);
            if (best.Count > _maximumResults)
            {
                best.RemoveAt(_maximumResults);
            }
        }
    }

    private readonly record struct Candidate(int Score, string Text, string Path, string Project, string Kind, int TypeLength = 0, string? TypeName = null);

    private sealed class CandidateComparer : IComparer<Candidate>
    {
        internal static readonly CandidateComparer Instance = new();

        public int Compare(Candidate x, Candidate y)
        {
            var result = x.Score.CompareTo(y.Score);
            result = result != 0 ? result : StringComparer.Ordinal.Compare(x.Text, y.Text);
            result = result != 0 ? result : StringComparer.Ordinal.Compare(x.Path, y.Path);
            result = result != 0 ? result : StringComparer.Ordinal.Compare(x.Project, y.Project);
            return result != 0 ? result : StringComparer.Ordinal.Compare(x.Kind, y.Kind);
        }
    }
}
