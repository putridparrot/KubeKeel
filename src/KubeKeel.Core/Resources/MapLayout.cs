namespace KubeKeel.Resources;

/// <summary>Where a box goes: its column (counting only the columns in use) and row.</summary>
public sealed record MapPlace(MapNode Node, int Column, int Row);

/// <summary>
/// Places the map's boxes in columns (Ingress → Pod, left to right; empty columns dropped) and rows. Each connected
/// part (one app's chain) gets its own band of rows, so chains don't interleave; within a band, a column's boxes are
/// ordered by where the boxes pointing at them are (the barycenter), so most edges run straight across.
/// </summary>
public static class MapLayout
{
    public static IReadOnlyList<MapPlace> Arrange(ResourceMapGraph graph)
    {
        var columns = graph.Nodes.Select(n => n.Column).Distinct().Order().ToList();
        var columnOf = columns.Select((c, i) => (c, i)).ToDictionary(p => p.c, p => p.i);
        var incoming = graph.Edges.ToLookup(e => e.To, e => e.From);
        var places = new List<MapPlace>();
        var row = new Dictionary<string, double>(StringComparer.Ordinal);
        var band = 0;

        foreach (var part in Parts(graph))
        {
            var height = 0;
            foreach (var column in columns)
            {
                // by where their parents are (in this band), then by name; boxes with no parent keep name order
                var boxes = part.Where(n => n.Column == column)
                    .Select(n => (Node: n, Key: incoming[n.Id].Where(row.ContainsKey).Select(p => row[p]).DefaultIfEmpty(double.MaxValue).Average()))
                    .OrderBy(b => b.Key).ThenBy(b => b.Node.Item.Name, StringComparer.Ordinal)
                    .Select(b => b.Node)
                    .ToList();

                for (var i = 0; i < boxes.Count; i++)
                {
                    row[boxes[i].Id] = band + i;
                    places.Add(new MapPlace(boxes[i], columnOf[column], band + i));
                }

                height = Math.Max(height, boxes.Count);
            }

            band += height;
        }

        return places;
    }

    // the connected parts, biggest first (the app with most to it at the top), then by their first box's name
    private static IEnumerable<List<MapNode>> Parts(ResourceMapGraph graph)
    {
        var left = graph.Nodes.ToDictionary(n => n.Id, StringComparer.Ordinal);
        var parts = new List<List<MapNode>>();
        while (left.Count > 0)
        {
            var part = graph.Around(left.Keys.First()).Nodes.ToList();
            parts.Add(part);
            foreach (var node in part)
            {
                left.Remove(node.Id);
            }
        }

        return parts.OrderByDescending(p => p.Count).ThenBy(p => p.Min(n => n.Item.Name), StringComparer.Ordinal);
    }
}
