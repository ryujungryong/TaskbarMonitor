using System.Windows;

namespace TaskbarMonitor;

/// <summary>
/// Where the overlay lands inside the taskbar band, in DIPs, plus whether the
/// requested strip actually fit. When it did not, the bounds are clamped to the
/// band so nothing spills onto the desktop, and <see cref="Constraint"/> says
/// what to change.
/// </summary>
public readonly record struct OverlayPlacement(Rect Bounds, bool FitsWidth, bool FitsHeight)
{
    public bool Fits => FitsWidth && FitsHeight;

    public string? Constraint => (FitsWidth, FitsHeight) switch
    {
        (true, true) => null,
        (true, false) => "글꼴이 작업 표시줄 높이보다 커서 잘립니다. 글꼴 크기를 줄이세요.",
        (false, true) => "표시할 지표가 작업 표시줄의 빈 공간보다 넓어 잘립니다. 지표를 줄이거나 글꼴을 줄이세요.",
        _ => "작업 표시줄의 빈 공간이 부족해 잘립니다. 글꼴 크기와 표시 지표를 줄이세요.",
    };
}

/// <summary>
/// Pure placement maths: fills the taskbar's real free gaps, left to right, and
/// never returns bounds outside the taskbar.
/// </summary>
public static class TaskbarLayout
{
    /// <summary>Gap kept between the overlay, the taskbar edges and neighbouring windows.</summary>
    public const double Margin = 6;

    public static OverlayPlacement Compute(
        Rect taskbar,
        IReadOnlyList<(double Left, double Right)> occupied,
        double desiredWidth,
        double desiredHeight,
        double margin = Margin,
        Rect? keep = null)
    {
        var bandLeft = taskbar.Left + margin;
        var bandRight = taskbar.Right - margin;
        var bandHeight = Math.Max(1, taskbar.Height - 2 * margin);

        var height = Math.Min(desiredHeight, bandHeight);
        var fitsHeight = desiredHeight <= bandHeight + 0.5;
        var top = taskbar.Top + (taskbar.Height - height) / 2;

        // Stay where the strip is while that spot is free, and grow or shrink to the
        // right inside it. Recomputing the whole band every tick made two adjacent
        // taskbar widgets chase each other sideways and jump when a reading changed.
        if (keep is { } current
            && current.Left >= bandLeft - 0.5
            && current.Right <= bandRight + 0.5
            && occupied.All(o => o.Right + margin <= current.Left + 0.5 || o.Left - margin >= current.Right - 0.5))
        {
            var room = bandRight - current.Left;
            foreach (var o in occupied)
            {
                if (o.Left - margin >= current.Left + 0.5)
                {
                    room = Math.Min(room, o.Left - margin - current.Left);
                }
            }

            var keptWidth = Math.Min(desiredWidth, room);
            if (keptWidth >= 1)
            {
                return new OverlayPlacement(new Rect(current.Left, top, keptWidth, height), keptWidth >= desiredWidth - 0.5, fitsHeight);
            }
        }

        var gaps = FreeGaps(occupied, margin, bandLeft, bandRight);

        // Stay in the gap the strip already occupies and only move when that gap can no
        // longer hold it: a reading that gains or loses a digit must not make the strip
        // jump across the taskbar. The shell also drops taskbar children while Start or
        // a flyout is open, which used to re-park the strip on top of a neighbour.
        var anchor = keep?.Left ?? bandLeft;
        var byDistance = gaps.OrderBy(g => Math.Abs(g.Left - anchor)).ToList();
        var chosen = byDistance.FirstOrDefault(g => g.Right - g.Left >= desiredWidth - 0.5);
        if (chosen.Right <= chosen.Left && byDistance.Count > 0)
        {
            chosen = byDistance[0];
        }

        var gapWidth = chosen.Right - chosen.Left;
        var fitsWidth = gapWidth >= desiredWidth - 0.5 && gapWidth > 0;
        var width = fitsWidth ? desiredWidth
            : gapWidth > 0 ? Math.Min(desiredWidth, gapWidth)
            : bandRight - bandLeft;
        var left = gapWidth > 0 ? Math.Clamp(anchor, chosen.Left, chosen.Right - width) : bandLeft;

        if (width < 1)
        {
            width = 1;
        }

        if (!double.IsFinite(left))
        {
            left = bandLeft;
        }

        return new OverlayPlacement(new Rect(left, top, width, height), fitsWidth, fitsHeight);
    }

    private static List<(double Left, double Right)> FreeGaps(
        IReadOnlyList<(double Left, double Right)> occupied,
        double margin,
        double bandLeft,
        double bandRight)
    {
        var spans = occupied
            .Select(o => (
                Left: Math.Max(o.Left - margin, bandLeft),
                Right: Math.Min(o.Right + margin, bandRight)))
            .Where(s => s.Right > s.Left)
            .OrderBy(s => s.Left)
            .ToList();

        var gaps = new List<(double Left, double Right)>();
        var cursor = bandLeft;
        foreach (var span in spans)
        {
            if (span.Left > cursor)
            {
                gaps.Add((cursor, span.Left));
            }

            cursor = Math.Max(cursor, span.Right);
        }

        if (cursor < bandRight)
        {
            gaps.Add((cursor, bandRight));
        }

        return gaps;
    }
}
