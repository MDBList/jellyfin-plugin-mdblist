using System.Text.Json.Serialization;

namespace MdbListSync;

/// <summary>
/// What a library item had when last seen, which tells a change made since.
/// A value is null (not watched, not rated), a rating, or a watch's UTC date
/// as "yyyy-MM-ddTHH:mm:ss" (empty when unknown).
/// </summary>
/// <param name="Title">The key of the title it was, <see cref="TitleRules.Key"/>.</param>
/// <param name="Value">The value.</param>
/// <param name="Ask">
/// Whether MDBList has to be asked about it: a change there couldn't be made,
/// as the item was gone or the server refused it.
/// </param>
/// <param name="Removed">Whether that change was a removal.</param>
/// <param name="Live">
/// What another copy of the title was given since. The server can have one
/// value for all copies, and says only of one that it was changed: this one
/// having it too isn't news.
/// </param>
public sealed record SeenCopy(
    string Title,
    string? Value,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Ask = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Removed = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Live = null);
