using System;
using System.Collections.Generic;

namespace RomesteadBot;

/// <summary>
/// 基于地格的 A* 寻路。网格来自 Terrain（服务端 get-chunk）。
/// 8 方向，禁止斜穿墙角。
/// </summary>
public static class PathFinder
{
    readonly struct Node
    {
        public readonly int X, Y;
        public Node(int x, int y) { X = x; Y = y; }
    }

    static readonly (int dx, int dy, float cost)[] Dirs =
    {
        ( 1, 0, 1f), (-1, 0, 1f), ( 0, 1, 1f), ( 0,-1, 1f),
        ( 1, 1, 1.4142f), ( 1,-1, 1.4142f), (-1, 1, 1.4142f), (-1,-1, 1.4142f),
    };

    /// <summary>
    /// 求地格路径。返回从起点到终点的地块坐标序列（含首尾）。
    /// 失败返回 null。
    /// </summary>
    public static List<(int tx, int ty)> Find(Terrain terrain, int sx, int sy, int gx, int gy, int maxNodes = 20000,
        Func<(int x, int y), bool>? allowed = null)
    {
        if (sx == gx && sy == gy) return new List<(int, int)> { (sx, sy) };

        // 终点不可走时不放弃：改找终点附近最近的可走格
        if (terrain.WalkableAt2(gx, gy) != true)
        {
            var alt = NearestWalkable(terrain, gx, gy, 6);
            if (alt == null) return null;
            (gx, gy) = alt.Value;
        }
        if (allowed?.Invoke((gx, gy)) == false) return null;

        var open = new PriorityQueue<(int x, int y), float>();
        var gScore = new Dictionary<(int, int), float>();
        var cameFrom = new Dictionary<(int, int), (int, int)>();
        var closed = new HashSet<(int, int)>();

        var start = (sx, sy);
        gScore[start] = 0f;
        open.Enqueue(start, H(sx, sy, gx, gy));

        int expanded = 0;
        while (open.Count > 0)
        {
            if (++expanded > maxNodes) return null;
            var cur = open.Dequeue();
            if (closed.Contains(cur)) continue;
            closed.Add(cur);

            if (cur.x == gx && cur.y == gy)
                return Reconstruct(cameFrom, cur);

            float curG = gScore[cur];
            foreach (var (dx, dy, cost) in Dirs)
            {
                int nx = cur.x + dx, ny = cur.y + dy;
                if (closed.Contains((nx, ny))) continue;
                if (allowed?.Invoke((nx, ny)) == false) continue;

                var w = terrain.WalkableAt2(nx, ny);
                if (w != true) continue;   // null=未知，也当不可走，避免撞墙

                // 斜走要求两侧也可走，防止穿墙角
                if (dx != 0 && dy != 0)
                {
                    if (terrain.WalkableAt2(cur.x + dx, cur.y) != true) continue;
                    if (terrain.WalkableAt2(cur.x, cur.y + dy) != true) continue;
                }

                float ng = curG + cost;
                var nb = (nx, ny);
                if (gScore.TryGetValue(nb, out var old) && ng >= old) continue;

                gScore[nb] = ng;
                cameFrom[nb] = cur;
                open.Enqueue(nb, ng + H(nx, ny, gx, gy));
            }
        }
        return null;
    }

    static float H(int x, int y, int gx, int gy)
    {
        float dx = Math.Abs(x - gx), dy = Math.Abs(y - gy);
        // 八方向启发：对角优先
        return (dx + dy) + (1.4142f - 2f) * Math.Min(dx, dy);
    }

    static List<(int, int)> Reconstruct(Dictionary<(int, int), (int, int)> cameFrom, (int x, int y) cur)
    {
        var path = new List<(int, int)> { cur };
        while (cameFrom.TryGetValue(cur, out var prev))
        {
            cur = prev;
            path.Add(cur);
        }
        path.Reverse();
        return path;
    }

    static (int, int)? NearestWalkable(Terrain terrain, int cx, int cy, int radius)
    {
        for (int r = 1; r <= radius; r++)
        {
            for (int dy = -r; dy <= r; dy++)
            for (int dx = -r; dx <= r; dx++)
            {
                if (Math.Abs(dx) != r && Math.Abs(dy) != r) continue;
                if (terrain.WalkableAt2(cx + dx, cy + dy) == true) return (cx + dx, cy + dy);
            }
        }
        return null;
    }
}
