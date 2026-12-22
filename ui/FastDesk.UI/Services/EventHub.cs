using FastDesk.Core;

namespace FastDesk.UI.Services;

/// <summary>
/// The main window is the single consumer of core events (events.poll drains the queue);
/// it re-broadcasts them here so every open viewer can react on the UI thread.
/// </summary>
public static class EventHub
{
    public static event Action<CoreEvent>? Received;
    public static void Raise(CoreEvent e) => Received?.Invoke(e);

    /// <summary>A viewer changed documents (extract, split, page edits…): the desk reloads right away.</summary>
    public static event Action? DeskEdited;
    public static void Edited() => DeskEdited?.Invoke();
}
