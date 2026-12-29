using System.Text;

namespace TrafficScope.Core.Runner;

/// <summary>
/// What one row sends, only to compare rows with each other (<see cref="Preflight.JudgeSameRequests"/>): without the
/// values that are new for every request ($guid, times) and without the part of the address after "#", which is never
/// sent. Not the journaled <see cref="PreparedRequest.RequestHash"/>. A row is rendered again only when it has to be.
/// </summary>
internal sealed class RowSend
{
    sealed record Parts(string Address, string Content, string Headers, string Fragment, bool CanSend);

    readonly Func<RowOverride?, PreparedRequest> _render;
    readonly RowOverride? _edit;
    Parts? _sent, _fromFile;

    /// <param name="first">The row as the check rendered it.</param>
    /// <param name="edit">The edit in the plan, which <paramref name="first"/> contains.</param>
    /// <param name="render">Renders the row with <see cref="SendOnce.FixedDynamic"/>; null = with the edit of the plan.</param>
    public RowSend(PreparedRequest first, RowOverride? edit, Func<RowOverride?, PreparedRequest> render)
    {
        (_edit, _render) = (edit, render);
        HasGenerated = first.Dynamic.Count > 0;
        if (!HasGenerated) _sent = Of(first);
    }

    Parts Sent => _sent ??= Of(_render(null));

    /// <summary>The request has a value that is new every time: an ID, the time or a random number.</summary>
    public bool HasGenerated { get; }
    public bool IsEdited => _edit is not null;
    /// <summary>The user edited the headers, not only the body.</summary>
    public bool HasEditedHeaders => _edit?.Headers is not null;
    /// <summary>Method and address, which an edit never changes.</summary>
    public string Address => Sent.Address;
    /// <summary>Method, address and body.</summary>
    public string Content => Sent.Content;
    public string Headers => Sent.Headers;
    /// <summary>The part of the address after "#".</summary>
    public string Fragment => Sent.Fragment;
    public string Full => Sent.Content + Sent.Headers;
    /// <summary><see cref="Full"/> without the user's edit; null when the row could not be sent without it.</summary>
    public string? FullFromFile => FromFile is { } p ? p.Content + p.Headers : null;
    /// <summary><see cref="Headers"/> without the user's edit; null when the row could not be sent without it.</summary>
    public string? HeadersFromFile => FromFile?.Headers;
    Parts? FromFile => !IsEdited ? Sent : (_fromFile ??= Of(_render(new RowOverride()))) is { CanSend: true } p ? p : null;

    /// <summary>An edit of which only the hash is known changes nothing compared with this row.</summary>
    public bool IsSameAsEdit(string hash) => (_editHashes ??= IsEdited ? [_edit!.Hash(), BodyHash(_render(null)), BodyHash(_render(new RowOverride()))] : [BodyHash(_render(null))]).Contains(hash);
    string[]? _editHashes;

    static string BodyHash(PreparedRequest p) => new RowOverride { Body = Encoding.UTF8.GetString(p.Body ?? []) }.Hash();

    static Parts Of(PreparedRequest p)
    {
        var url = p.Uri?.AbsoluteUri ?? p.Url;
        int hash = url.IndexOf('#');
        var sentUrl = hash < 0 ? url : url[..hash];
        return new(Hashing.RequestHash(p.Method, sentUrl, [], null), Hashing.RequestHash(p.Method, sentUrl, [], p.Body), Hashing.RequestHash("", "", p.Headers, null), hash < 0 ? "" : url[hash..], p.CanSend);
    }
}
