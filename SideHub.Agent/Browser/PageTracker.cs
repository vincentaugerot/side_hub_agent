namespace SideHub.Agent.Browser;

/// <summary>
/// The pages (tabs) of a terminal's browser, and which one the CLI works in: the one it opened or navigated last.
/// DevTools says which pages exist and where they are, not which tab Playwright selected; a CLI acts on the tab it just
/// opened or sent somewhere, so that one is followed.
/// </summary>
public sealed class PageTracker
{
    public sealed record Page(string Id, string Url, string Title, long Touched);

    private readonly Dictionary<string, Page> _pages = new(StringComparer.Ordinal);
    private long _clock;

    public int Count => _pages.Count;

    public Page? Active => _pages.Values.MaxBy(p => p.Touched);

    /// <summary>A page created, or its address or title changed. A new page, or a new address, makes it the active one.</summary>
    public void Upsert(string id, string? url, string? title)
    {
        url ??= "";
        title ??= "";
        if (!_pages.TryGetValue(id, out var known))
            _pages[id] = new Page(id, url, title, ++_clock);
        else if (known.Url != url)
            _pages[id] = known with { Url = url, Title = title, Touched = ++_clock };
        else if (known.Title != title)
            _pages[id] = known with { Title = title };
    }

    public void Remove(string id) => _pages.Remove(id);
}
