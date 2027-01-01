using Windows.Storage;

namespace Southerly;

/// <summary>
/// The place shown by every Southerly widget that hasn't been given its own. Windows treats the one on the lock
/// screen and the one on the Widgets board as unrelated widgets, so this is what keeps them together.
/// </summary>
internal static class SharedPlace
{
    private const string Sep = "|||";
    private static readonly Lock Gate = new();
    private static readonly ApplicationDataContainer Settings = ApplicationData.Current.LocalSettings;

    /// <summary>Raised in the background when the other widgets should switch to a new place.</summary>
    public static event Action? Changed;

    public static (string Suburb, string Id) Current =>
        (Settings.Values["place"] as string)?.Split(Sep) is [var suburb, var id] ? (suburb, id) : ("", "");

    public static void Choose(string suburb, string id)
    {
        lock (Gate) Save(suburb, id);
        Task.Run(() =>
        {
            try { Changed?.Invoke(); }
            catch (Exception ex) { Console.WriteLine($"Sharing the place failed: {ex.Message}"); }
        });
    }

    /// <summary>Updates how the place is saved, unless another has been chosen since.</summary>
    public static void Replace(string oldId, string suburb, string id)
    {
        lock (Gate)
            if (Current.Id == oldId) Save(suburb, id);
    }

    private static void Save(string suburb, string id) => Settings.Values["place"] = suburb + Sep + id;
}
