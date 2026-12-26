namespace MdbListSync;

/// <summary>
/// What a sync did.
/// </summary>
/// <param name="PushedAdd">Titles sent as watched or rated.</param>
/// <param name="PushedRemove">Titles sent as unwatched or unrated.</param>
/// <param name="Applied">Library items changed.</param>
/// <param name="Full">Whether MDBList's full list was read, rather than its recent changes.</param>
internal sealed record SyncCounts(int PushedAdd, int PushedRemove, int Applied, bool Full)
{
    internal int Rejected { get; init; }

    /// <summary>Gets how MDBList was read, for the run summary.</summary>
    public string Mode => Full ? "full" : "incremental";
}
