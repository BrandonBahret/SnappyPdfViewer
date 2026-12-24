using System.Windows;
using System.Windows.Media;

namespace SnappyPdfViewer.Services;

public readonly record struct HighlightMarker(double X, double Top, double Bottom);

/// <summary>Unified highlight silhouette in page-local pixel coordinates (fill rule: even-odd).</summary>
public sealed record HighlightSilhouette(
    Geometry? Geometry,
    IReadOnlyList<HighlightMarker> Markers,
    int ContourCount,
    int CornerCount)
{
    public static readonly HighlightSilhouette Empty =
        new(null, Array.Empty<HighlightMarker>(), 0, 0);

    public bool HasPath => Geometry is not null;
}

/// <summary>
/// Port of textglide's silhouette builder. Turns obstacle-safe highlight rects into one padded,
/// bridged, rounded-corner union outline in screen-space pixel coordinates, so selected prose
/// reads as a single cushioned shape instead of raw glyph-width stripes.
/// </summary>
public static class TextGlideSilhouette
{
    private readonly record struct Pt(double X, double Y);

    private readonly record struct Interval(double Left, double Right);

    private sealed class Box
    {
        public double X;
        public double Y;
        public double Right;
        public double Bottom;
    }

    private sealed class Edge
    {
        public Pt A;
        public Pt B;
    }

    private readonly record struct Corner(Pt Before, Pt Vertex, Pt After);

    private readonly record struct ContourBounds(double Left, double Right, double Top, double Bottom);

    /// <summary>Edges closer than this (px) are meant to line up.</summary>
    private const double SnapPx = 0.5;

    // Kept for value semantics when grouping chained edges at shared vertices.
    private static readonly PtComparer PointComparer = new();

    /// <summary>
    /// Build the page-local pixel silhouette for the current viewport size. The silhouette is
    /// always constructed in the text's own logical orientation (so padding, bridging and corner
    /// rounding follow horizontal prose even on rotated pages), then rotated into screen space.
    /// </summary>
    public static HighlightSilhouette BuildForPage(
        PageSelectionSlice slice,
        int rotation,
        double pageWidth,
        double pageHeight,
        double? scale = null,
        double? lineEm = null)
    {
        int normalizedRotation = TextGlideGeometry.NormalizeCardinalRotation(rotation);
        bool swapped = normalizedRotation is 90 or 270;
        double logicalWidth = swapped ? pageHeight : pageWidth;
        double logicalHeight = swapped ? pageWidth : pageHeight;

        var shape = Build(
            slice.Rects,
            logicalWidth,
            logicalHeight,
            scale,
            lineEm,
            slice.Obstacles);
        if (!shape.HasPath || normalizedRotation == 0) return shape;

        var transformed = shape.Geometry!.Clone();
        transformed.Transform = new MatrixTransform(
            RotationMatrix(normalizedRotation, logicalWidth, logicalHeight));
        transformed.Freeze();
        return shape with { Geometry = transformed };
    }

    private static Matrix RotationMatrix(int rotation, double logicalWidth, double logicalHeight) => rotation switch
    {
        90 => new Matrix(0, 1, -1, 0, logicalHeight, 0),
        180 => new Matrix(-1, 0, 0, -1, logicalWidth, logicalHeight),
        270 => new Matrix(0, -1, 1, 0, 0, logicalWidth),
        _ => Matrix.Identity,
    };

    public static HighlightSilhouette Build(
        IReadOnlyList<Rect> rects,
        double pageWidth,
        double pageHeight,
        double? scale = null,
        double? lineEm = null,
        IReadOnlyList<Rect>? obstacles = null)
    {
        if (!(pageWidth > 0 && pageHeight > 0))
            return HighlightSilhouette.Empty;

        var validRects = new List<Rect>(rects.Count);
        for (int i = 0; i < rects.Count; i++)
        {
            if (TextGlideGeometry.IsValidRect(rects[i])) validRects.Add(rects[i]);
        }
        if (validRects.Count == 0)
            return HighlightSilhouette.Empty;

        // Prefer the page's constant body em height so padding, corner radius, bridge thresholds,
        // and left-rail offset never shift on already-selected lines as selection grows across lines.
        double estimatedEm;
        if (lineEm.HasValue && double.IsFinite(lineEm.Value) && lineEm.Value > 0)
        {
            estimatedEm = lineEm.Value;
        }
        else
        {
            var rawHeights = validRects
                .Select(r => r.Height * pageHeight)
                .OrderBy(h => h)
                .ToList();
            // Standalone fallback: use lower quartile so tall equations/fractions don't skew body em.
            estimatedEm = rawHeights[(int)Math.Floor(rawHeights.Count * 0.25)];
        }

        double em = Math.Max(8, Math.Min(32, estimatedEm));
        double resolvedScale = scale ?? Math.Max(0.5, em / 14);

        // Balanced cushion around selected text, gracefully stepped down when an unselected obstacle sits nearby.
        double padX = Math.Max(2, em * 0.14);
        double[] padXSteps = { padX, padX * 0.75, padX * 0.5, padX * 0.25 };
        double padY = Math.Max(1.75, em * 0.14);
        double tightPadY = Math.Max(0.75, em * 0.06);

        var obstaclePx = new List<Rect>();
        if (obstacles is not null)
        {
            for (int i = 0; i < obstacles.Count; i++)
            {
                var o = obstacles[i];
                if (!TextGlideGeometry.IsValidRect(o)) continue;
                obstaclePx.Add(new Rect(
                    o.X * pageWidth,
                    o.Y * pageHeight,
                    o.Width * pageWidth,
                    o.Height * pageHeight));
            }
        }
        var obstacleGrid = new ObstacleGrid(obstaclePx, Math.Max(12, em * 2));
        double obstacleTol = Math.Max(0.5, em * 0.06);

        var boxes = new List<Box>(validRects.Count);
        for (int i = 0; i < validRects.Count; i++)
        {
            var r = validRects[i];
            double baseX = r.X * pageWidth;
            double baseY = r.Y * pageHeight;
            double baseR = TextGlideGeometry.Right(r) * pageWidth;
            double baseB = TextGlideGeometry.Bottom(r) * pageHeight;

            // Sideways, take at most half of the space to an unselected word: the other half is its own.
            double SidePad(double edge, int side)
            {
                foreach (double candidate in padXSteps)
                {
                    double reach = 2 * candidate + obstacleTol;
                    var probe = new Rect(
                        side < 0 ? edge - reach : edge,
                        baseY,
                        reach,
                        baseB - baseY);
                    if (obstacleGrid.IsClear(probe, obstacleTol)) return candidate;
                }
                return 0;
            }

            double? TryPadTop(double p)
            {
                double cy = Math.Max(0, baseY - p);
                var probe = new Rect(baseX, cy, baseR - baseX, baseY - cy);
                return obstacleGrid.IsClear(probe, obstacleTol) ? cy : null;
            }

            double? TryPadBottom(double p)
            {
                double cb = Math.Min(pageHeight, baseB + p);
                var probe = new Rect(baseX, baseB, baseR - baseX, cb - baseB);
                return obstacleGrid.IsClear(probe, obstacleTol) ? cb : null;
            }

            double x = Math.Max(0, baseX - SidePad(baseX, -1));
            double right = Math.Min(pageWidth, baseR + SidePad(baseR, 1));
            double y = TryPadTop(padY) ?? TryPadTop(tightPadY) ?? baseY;
            double bottom = TryPadBottom(padY) ?? TryPadBottom(tightPadY) ?? baseB;

            var box = new Box
            {
                X = Round3(x),
                Y = Round3(y),
                Right = Round3(right),
                Bottom = Round3(bottom),
            };
            if (box.Right > box.X && box.Bottom > box.Y)
                boxes.Add(box);
        }
        if (boxes.Count == 0)
            return HighlightSilhouette.Empty;

        boxes = boxes.OrderBy(b => b.Y).ThenBy(b => b.X).ToList();

        SnapEdges(boxes, isXAxis: true, obstacleGrid);
        SnapEdges(boxes, isXAxis: false, obstacleGrid);
        boxes = boxes.OrderBy(b => b.Y).ThenBy(b => b.X).ToList();

        // Bridge ONLY to the first overlapping row below (prevents skipping past short paragraph-ending lines!)
        // AND validate every bridge against ObstacleGrid + anti-stilt width ratio.
        var bridges = new List<Box>();
        double maxBridgeGap = Math.Max(14 * resolvedScale, em * 1.65);
        double tightLeadingGap = em * 0.65;

        for (int i = 0; i < boxes.Count; i++)
        {
            var a = boxes[i];
            double limitY = a.Bottom + maxBridgeGap;
            double firstRowMiddle = double.PositiveInfinity;

            for (int j = i + 1; j < boxes.Count; j++)
            {
                var b = boxes[j];
                if (b.Y > limitY || b.Y >= firstRowMiddle) break;

                double x = Math.Max(a.X, b.X);
                double r = Math.Min(a.Right, b.Right);
                double bridgeWidth = r - x;
                if (bridgeWidth <= 0) continue;

                // Remember the first overlapping row so we never jump past it to row i+2! Padded lines
                // usually touch, so a row that already joins `a` counts too, and the row after it starts
                // above its bottom edge.
                double gap = b.Y - a.Bottom;
                if (double.IsPositiveInfinity(firstRowMiddle) &&
                    (gap > 0 || b.Bottom > a.Bottom + em * 0.5))
                {
                    firstRowMiddle = (b.Y + b.Bottom) / 2;
                }
                if (gap <= 0) continue;

                if (gap > tightLeadingGap && bridgeWidth < Math.Max(em * 3.0, gap * 2.2))
                    continue;
                if (!obstacleGrid.IsClear(new Rect(x, a.Bottom, bridgeWidth, gap), obstacleTol))
                    continue;

                bridges.Add(new Box { X = x, Right = r, Y = a.Bottom, Bottom = b.Y });
            }
        }

        boxes.AddRange(bridges);
        boxes = boxes.OrderBy(b => b.Y).ToList();

        var ys = new List<double>();
        foreach (var box in boxes)
        {
            ys.Add(box.Y);
            ys.Add(box.Bottom);
        }
        ys = ys.Distinct().OrderBy(y => y).ToList();

        var edges = new List<Edge>();
        var previous = new List<Interval>();
        var active = new List<Box>();
        int boxCursor = 0;

        for (int i = 0; i < ys.Count; i++)
        {
            double y = ys[i];
            bool hasNext = i + 1 < ys.Count;
            double nextY = hasNext ? ys[i + 1] : 0;

            while (boxCursor < boxes.Count && boxes[boxCursor].Y <= y)
                active.Add(boxes[boxCursor++]);
            if (active.Count > 0)
                active = active.Where(b => b.Bottom > y).ToList();

            var current = new List<Interval>();
            if (hasNext)
            {
                var tall = active.Where(b => b.Bottom >= nextY).Select(b => new Interval(b.X, b.Right)).ToList();
                current = MergeIntervals(tall);
            }

            foreach (var seg in SubtractIntervals(current, previous))
            {
                edges.Add(new Edge { A = new Pt(seg.Left, y), B = new Pt(seg.Right, y) });
            }
            foreach (var seg in SubtractIntervals(previous, current))
            {
                edges.Add(new Edge { A = new Pt(seg.Right, y), B = new Pt(seg.Left, y) });
            }
            if (hasNext)
            {
                foreach (var seg in current)
                {
                    edges.Add(new Edge { A = new Pt(seg.Right, y), B = new Pt(seg.Right, nextY) });
                    edges.Add(new Edge { A = new Pt(seg.Left, nextY), B = new Pt(seg.Left, y) });
                }
            }
            previous = current;
        }

        var outgoing = new Dictionary<Pt, List<Edge>>(PointComparer);
        foreach (var edge in edges)
        {
            if (!outgoing.TryGetValue(edge.A, out var list))
            {
                list = new List<Edge>();
                outgoing[edge.A] = list;
            }
            list.Add(edge);
        }

        var used = new HashSet<Edge>();
        var contours = new List<List<Pt>>();

        foreach (var first in edges)
        {
            if (used.Contains(first)) continue;
            var pts = new List<Pt>();
            Edge? edge = first;
            while (edge is not null && !used.Contains(edge))
            {
                used.Add(edge);
                pts.Add(edge.A);
                if (edge.B.Equals(first.A)) break;
                double dx = edge.B.X - edge.A.X;
                double dy = edge.B.Y - edge.A.Y;
                List<Edge> candidates;
                if (!outgoing.TryGetValue(edge.B, out var all))
                    candidates = new List<Edge>();
                else
                    candidates = all.Where(e => !used.Contains(e)).ToList();

                double Turn(Edge e)
                {
                    double ex = e.B.X - e.A.X;
                    double ey = e.B.Y - e.A.Y;
                    return Math.Atan2(dx * ey - dy * ex, dx * ex + dy * ey);
                }

                edge = candidates.OrderByDescending(Turn).FirstOrDefault();
            }

            var simplified = SimplifyContour(pts);
            if (simplified.Count >= 4) contours.Add(simplified);
        }

        double cornerRadius = Math.Max(3, Math.Min(6, em * 0.28));
        var outerBounds = new List<ContourBounds>();
        var emitted = new List<List<Corner>>();
        int cornerCount = 0;

        foreach (var pts in contours)
        {
            double top = double.PositiveInfinity;
            double bot = double.NegativeInfinity;
            double left = double.PositiveInfinity;
            double rightEdge = double.NegativeInfinity;
            double area = 0;
            for (int i = 0; i < pts.Count; i++)
            {
                var p = pts[i];
                var n = pts[(i + 1) % pts.Count];
                if (p.Y < top) top = p.Y;
                if (p.Y > bot) bot = p.Y;
                if (p.X < left) left = p.X;
                if (p.X > rightEdge) rightEdge = p.X;
                area += p.X * n.Y - n.X * p.Y;
            }
            if (area > 0)
                outerBounds.Add(new ContourBounds(left, rightEdge, top, bot));

            // Fixed page-derived radius (roundedContour already clamps each corner individually to half-edge length)
            // so line 1's top corners never morph when selection extends onto line 2.
            var corners = RoundedContour(pts, cornerRadius);
            if (corners.Count >= 3)
            {
                emitted.Add(corners);
                cornerCount += corners.Count;
            }
        }

        if (emitted.Count == 0)
            return HighlightSilhouette.Empty;

        var geometry = new StreamGeometry();
        geometry.FillRule = FillRule.EvenOdd;
        using (var ctx = geometry.Open())
        {
            foreach (var corners in emitted)
            {
                ctx.BeginFigure(new Point(corners[0].Before.X, corners[0].Before.Y), isFilled: true, isClosed: true);
                for (int i = 0; i < corners.Count; i++)
                {
                    var c = corners[i];
                    if (i > 0)
                        ctx.LineTo(new Point(c.Before.X, c.Before.Y), isStroked: true, isSmoothJoin: false);
                    ctx.QuadraticBezierTo(
                        new Point(c.Vertex.X, c.Vertex.Y),
                        new Point(c.After.X, c.After.Y),
                        isStroked: true,
                        isSmoothJoin: false);
                }
            }
        }
        geometry.Freeze();

        // Merge outer contours that share column X-overlap AND sit within a normal section gap
        // into ONE continuous thin left rail; keep large voids (figures/diagrams) separated.
        double maxRailGap = Math.Max(24 * resolvedScale, em * 2.4);
        var railGroups = new List<ContourBounds>();
        foreach (var b in outerBounds.OrderBy(b => b.Top).ThenBy(b => b.Left))
        {
            int found = -1;
            for (int i = 0; i < railGroups.Count; i++)
            {
                var g = railGroups[i];
                if (Math.Min(g.Right, b.Right) - Math.Max(g.Left, b.Left) > em * 0.6 &&
                    b.Top - g.Bottom <= maxRailGap)
                {
                    found = i;
                    break;
                }
            }
            if (found >= 0)
            {
                var g = railGroups[found];
                railGroups[found] = new ContourBounds(
                    Math.Min(g.Left, b.Left),
                    Math.Max(g.Right, b.Right),
                    Math.Min(g.Top, b.Top),
                    Math.Max(g.Bottom, b.Bottom));
            }
            else
            {
                railGroups.Add(b);
            }
        }

        var markers = new List<HighlightMarker>();
        foreach (var g in railGroups)
        {
            if (g.Bottom - g.Top > em * 1.9 && g.Right - g.Left > em * 4.5)
            {
                markers.Add(new HighlightMarker(
                    Math.Max(2, g.Left - Math.Max(6, em * 0.48)),
                    g.Top + 3,
                    g.Bottom - 3));
            }
        }

        return new HighlightSilhouette(geometry, markers, emitted.Count, cornerCount);
    }

    private static double Round3(double n) => Math.Floor(n * 1000 + 0.5) / 1000;

    private static List<Interval> MergeIntervals(List<Interval> intervals)
    {
        intervals.Sort((a, b) => a.Left.CompareTo(b.Left));
        var merged = new List<Interval>();
        foreach (var interval in intervals)
        {
            if (merged.Count > 0 && interval.Left <= merged[^1].Right)
            {
                var last = merged[^1];
                merged[^1] = new Interval(last.Left, Math.Max(last.Right, interval.Right));
            }
            else
            {
                merged.Add(interval);
            }
        }
        return merged;
    }

    private static List<Interval> SubtractIntervals(List<Interval> a, List<Interval> b)
    {
        var result = new List<Interval>();
        foreach (var (left, right) in a)
        {
            double start = left;
            foreach (var (cutLeft, cutRight) in b)
            {
                if (cutRight <= start || cutLeft >= right) continue;
                if (cutLeft > start) result.Add(new Interval(start, cutLeft));
                start = Math.Max(start, cutRight);
                if (start >= right) break;
            }
            if (start < right) result.Add(new Interval(start, right));
        }
        return result;
    }

    private static List<Pt> SimplifyContour(List<Pt> points)
    {
        var deduped = new List<Pt>();
        foreach (var p in points)
        {
            if (deduped.Count == 0)
            {
                deduped.Add(p);
                continue;
            }
            var prev = deduped[^1];
            if (Math.Sqrt((p.X - prev.X) * (p.X - prev.X) + (p.Y - prev.Y) * (p.Y - prev.Y)) > 1e-3)
                deduped.Add(p);
        }
        while (deduped.Count > 1)
        {
            var first = deduped[0];
            var last = deduped[^1];
            if (Math.Sqrt((first.X - last.X) * (first.X - last.X) + (first.Y - last.Y) * (first.Y - last.Y)) <= 1e-3)
                deduped.RemoveAt(deduped.Count - 1);
            else
                break;
        }
        if (deduped.Count < 3) return new List<Pt>();

        var filtered = new List<Pt>(deduped.Count);
        for (int i = 0; i < deduped.Count; i++)
        {
            var p = deduped[i];
            var a = deduped[(i + deduped.Count - 1) % deduped.Count];
            var b = deduped[(i + 1) % deduped.Count];
            if (Math.Abs((p.X - a.X) * (b.Y - p.Y) - (p.Y - a.Y) * (b.X - p.X)) > 1e-4)
                filtered.Add(p);
        }
        return filtered;
    }

    /// <summary>Outer corners take `radius`; inner ones take half so they never flare at word ends.</summary>
    private static List<Corner> RoundedContour(List<Pt> rawPoints, double radius)
    {
        var points = SimplifyContour(rawPoints);
        if (points.Count < 3) return new List<Corner>();

        var corners = new List<Corner>(points.Count);
        for (int i = 0; i < points.Count; i++)
        {
            var vertex = points[i];
            var prev = points[(i + points.Count - 1) % points.Count];
            var next = points[(i + 1) % points.Count];
            double incoming = Math.Sqrt((vertex.X - prev.X) * (vertex.X - prev.X) + (vertex.Y - prev.Y) * (vertex.Y - prev.Y));
            double outgoing = Math.Sqrt((next.X - vertex.X) * (next.X - vertex.X) + (next.Y - vertex.Y) * (next.Y - vertex.Y));
            if (incoming <= 1e-4 || outgoing <= 1e-4) continue;

            bool convex =
                (vertex.X - prev.X) * (next.Y - vertex.Y) -
                (vertex.Y - prev.Y) * (next.X - vertex.X) > 0;
            double r = Math.Min(convex ? radius : radius / 2, Math.Min(incoming / 2, outgoing / 2));
            corners.Add(new Corner(
                new Pt(
                    vertex.X + (prev.X - vertex.X) * r / incoming,
                    vertex.Y + (prev.Y - vertex.Y) * r / incoming),
                vertex,
                new Pt(
                    vertex.X + (next.X - vertex.X) * r / outgoing,
                    vertex.Y + (next.Y - vertex.Y) * r / outgoing)));
        }
        return corners;
    }

    /// <summary>
    /// Align box edges that differ by a fraction of a pixel, so the union has no hairline slits or steps.
    /// Each group of near-equal edges takes its lowest or highest value, whichever keeps every box that
    /// has to grow off the obstacles. When neither does, the group stays as it is.
    /// </summary>
    private static void SnapEdges(List<Box> boxes, bool isXAxis, ObstacleGrid obstacles)
    {
        var edges = new List<(Box Box, bool IsLow, double At)>(boxes.Count * 2);
        foreach (var box in boxes)
        {
            edges.Add((box, true, isXAxis ? box.X : box.Y));
            edges.Add((box, false, isXAxis ? box.Right : box.Bottom));
        }
        edges.Sort((a, b) => a.At.CompareTo(b.At));

        for (int start = 0; start < edges.Count;)
        {
            int end = start + 1;
            while (end < edges.Count && edges[end].At - edges[start].At <= SnapPx) end++;
            double from = edges[start].At;
            double to = edges[end - 1].At;
            if (from == to)
            {
                start = end;
                continue;
            }

            bool IsSafe(double target)
            {
                for (int i = start; i < end; i++)
                {
                    var (box, isLow, at) = edges[i];
                    double grown = isLow ? at - target : target - at;
                    if (grown <= 0) continue;
                    double near = Math.Min(at, target);
                    Rect probe = isXAxis
                        ? new Rect(near, box.Y, grown, box.Bottom - box.Y)
                        : new Rect(box.X, near, box.Right - box.X, grown);
                    if (!obstacles.IsClear(probe, 0)) return false;
                }
                return true;
            }

            if (IsSafe(from))
            {
                Assign(target: from);
            }
            else if (IsSafe(to))
            {
                Assign(target: to);
            }

            void Assign(double target)
            {
                for (int i = start; i < end; i++)
                {
                    var (box, isLow, _) = edges[i];
                    if (isXAxis)
                    {
                        if (isLow) box.X = target;
                        else box.Right = target;
                    }
                    else
                    {
                        if (isLow) box.Y = target;
                        else box.Bottom = target;
                    }
                }
            }

            start = end;
        }
    }

    private sealed class PtComparer : IEqualityComparer<Pt>
    {
        public bool Equals(Pt a, Pt b) => a.X == b.X && a.Y == b.Y;

        public int GetHashCode(Pt p) => HashCode.Combine(p.X, p.Y);
    }
}
