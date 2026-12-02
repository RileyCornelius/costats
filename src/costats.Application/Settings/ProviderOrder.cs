namespace costats.Application.Settings;

public static class ProviderOrder
{
    /// <summary>
    /// Sorts <paramref name="ids"/> by the user's saved order. Ids the saved order doesn't mention keep
    /// their default order and go last; saved ids that no longer exist are ignored.
    /// </summary>
    public static IReadOnlyList<string> Apply(IEnumerable<string> ids, IEnumerable<string>? savedOrder)
    {
        var defaults = ids.ToList();
        var ordered = new List<string>(defaults.Count);

        foreach (var saved in savedOrder ?? [])
        {
            var match = defaults.FirstOrDefault(id => string.Equals(id, saved, StringComparison.OrdinalIgnoreCase));
            if (match is not null && !ordered.Contains(match))
            {
                ordered.Add(match);
            }
        }

        ordered.AddRange(defaults.Where(id => !ordered.Contains(id)));
        return ordered;
    }
}
