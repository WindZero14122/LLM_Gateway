namespace LLMGateway.App;

public static class SidebarGitDandelionLayout
{
    private const double MinCanvasWidth = 280.0;
    private const double TopPadding = 54.0;
    private const double BottomPadding = 44.0;
    private const double BaseTrunkStepY = 48.0;
    private const double StemSlotStepY = 56.0;
    private const double BaseCrownRadius = 84.0;
    private const double OuterRingBonus = 28.0;
    private const double HorizontalEdgeMargin = 18.0;

    public static GitDandelionLayoutResult Compute(GitDandelionSnapshot snapshot, double viewportWidthDip)
    {
        var width = Math.Max(MinCanvasWidth, double.IsFinite(viewportWidthDip) ? viewportWidthDip : 360.0);
        var centerX = Math.Round(width * 0.5, 1);

        var trunkIndexBySha = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < snapshot.TrunkCommits.Count; i++)
            trunkIndexBySha[snapshot.TrunkCommits[i].Sha] = i;

        var crownWorktrees = new List<GitWorktreeEntry>();
        var stemGroups = new Dictionary<int, List<(GitWorktreeEntry Worktree, bool OffWindow)>>();

        foreach (var wt in snapshot.Worktrees)
        {
            if (wt.IsBare)
                continue;

            var isOnHead = string.IsNullOrWhiteSpace(snapshot.MainHeadSha) ||
                           string.IsNullOrWhiteSpace(wt.MergeBaseSha) ||
                           string.Equals(wt.MergeBaseSha, snapshot.MainHeadSha, StringComparison.OrdinalIgnoreCase);

            if (isOnHead)
            {
                crownWorktrees.Add(wt);
            }
            else if (trunkIndexBySha.TryGetValue(wt.MergeBaseSha!, out var trunkIdx))
            {
                AddToGroup(stemGroups, trunkIdx, (wt, OffWindow: false));
            }
            else
            {
                var fallbackIndex = Math.Max(0, snapshot.TrunkCommits.Count - 1);
                AddToGroup(stemGroups, fallbackIndex, (wt, OffWindow: true));
            }
        }

        var hasTwoRings = crownWorktrees.Count > 5;
        var maxCrownRadius = Math.Min(
            BaseCrownRadius + (hasTwoRings ? OuterRingBonus : 0) + 16.0,
            Math.Max(68.0, (width * 0.5) - HorizontalEdgeMargin - 20.0));
        var receptacleY = Math.Round(TopPadding + (crownWorktrees.Count > 0 ? maxCrownRadius + 16.0 : 12.0), 1);

        // Compute dynamic Y coordinates for each trunk commit so grouped stem worktrees never overlap.
        var trunkCount = snapshot.TrunkCommits.Count;
        var trunkY = new double[trunkCount];
        var currentY = receptacleY;

        for (var i = 0; i < trunkCount; i++)
        {
            if (i > 0)
            {
                var prevMaxPerSide = GetMaxSideSlotCount(stemGroups, i - 1);
                var currMaxPerSide = GetMaxSideSlotCount(stemGroups, i);
                var prevHasBothSides = HasBothSides(stemGroups, i - 1);

                var belowPrev = prevMaxPerSide > 0
                    ? ((prevMaxPerSide - 1) * StemSlotStepY * 0.5) + (prevHasBothSides ? 46.0 : 34.0)
                    : BaseTrunkStepY * 0.5;
                var aboveCurr = currMaxPerSide > 0
                    ? ((currMaxPerSide - 1) * StemSlotStepY * 0.5) + 42.0
                    : BaseTrunkStepY * 0.5;

                currentY += Math.Max(BaseTrunkStepY, Math.Round(belowPrev + aboveCurr, 1));
            }

            trunkY[i] = Math.Round(currentY, 1);
        }

        var rays = new List<DandelionWorktreeRayLayout>(crownWorktrees.Count + stemGroups.Values.Sum(g => g.Count));

        // 1. Crown worktrees radiating upward like a dandelion pappus.
        var crownCount = crownWorktrees.Count;
        for (var i = 0; i < crownCount; i++)
        {
            var wt = crownWorktrees[i];
            var angleDeg = ComputeCrownAngleDegrees(i, crownCount);
            var angleRad = angleDeg * Math.PI / 180.0;

            var aheadBonus = Math.Min(wt.AheadCount, 5) * 4.0;
            var ringBonus = hasTwoRings && (i % 2 == 1) ? OuterRingBonus : 0.0;
            var desiredRadius = BaseCrownRadius + ringBonus + aheadBonus;
            var radius = Math.Min(desiredRadius, maxCrownRadius);

            var endX = Math.Clamp(
                centerX + Math.Sin(angleRad) * radius,
                HorizontalEdgeMargin + 14.0,
                width - HorizontalEdgeMargin - 14.0);
            var endY = Math.Max(TopPadding - 10.0, receptacleY - Math.Cos(angleRad) * radius);

            var midX = (centerX + endX) * 0.5;
            var midY = (receptacleY + endY) * 0.5;
            var bow = Math.Sin(angleRad) * 14.0;
            var control = new DandelionPoint(Math.Round(midX + bow, 1), Math.Round(midY - 6.0, 1));
            var start = new DandelionPoint(centerX, receptacleY);
            var end = new DandelionPoint(Math.Round(endX, 1), Math.Round(endY, 1));

            // Always place crown labels cleanly ABOVE the seed dot so they never collide with the dot or ray.
            var labelAnchor = new DandelionPoint(end.X, Math.Max(8.0, end.Y - 15.0));

            var dots = SampleQuadraticDots(start, control, end, Math.Min(wt.AheadCount, 4));
            rays.Add(new DandelionWorktreeRayLayout(
                Worktree: wt,
                Start: start,
                Control: control,
                End: end,
                LabelAnchor: labelAnchor,
                LabelAlignRight: false,
                LabelCentered: true,
                IsCrown: true,
                IsOffWindowBase: false,
                AheadDots: dots));
        }

        // 2. Stale worktrees grouped by their trunk commit, fanned vertically per side with zero overlap.
        var trunkNodes = new List<DandelionTrunkNodeLayout>(trunkCount);
        for (var i = 0; i < trunkCount; i++)
        {
            var anchorY = trunkY[i];
            var hasLeft = false;
            var hasRight = false;

            if (stemGroups.TryGetValue(i, out var group) && group.Count > 0)
            {
                var rightItems = new List<(GitWorktreeEntry Worktree, bool OffWindow)>();
                var leftItems = new List<(GitWorktreeEntry Worktree, bool OffWindow)>();

                for (var g = 0; g < group.Count; g++)
                {
                    if (g % 2 == 0)
                        rightItems.Add(group[g]);
                    else
                        leftItems.Add(group[g]);
                }

                hasRight = rightItems.Count > 0;
                hasLeft = leftItems.Count > 0;

                EmitStemSideRays(rays, rightItems, centerX, anchorY, width, placeRight: true);
                EmitStemSideRays(rays, leftItems, centerX, anchorY, width, placeRight: false);
            }

            var labelCenteredBelow = hasLeft && hasRight && i > 0;
            var labelOnLeft = !labelCenteredBelow && hasRight && !hasLeft;

            trunkNodes.Add(new DandelionTrunkNodeLayout(
                Commit: snapshot.TrunkCommits[i],
                X: centerX,
                Y: anchorY,
                IsMainHead: i == 0,
                LabelOnLeft: labelOnLeft,
                LabelCenteredBelow: labelCenteredBelow));
        }

        var lastTrunkY = trunkNodes.Count > 0 ? trunkNodes[^1].Y : receptacleY;
        var lowestRayY = rays.Count > 0 ? rays.Max(r => r.End.Y) : receptacleY;
        var canvasHeight = Math.Round(Math.Max(lastTrunkY, lowestRayY) + BottomPadding, 1);

        return new GitDandelionLayoutResult(
            CanvasWidth: width,
            CanvasHeight: canvasHeight,
            ReceptacleX: centerX,
            ReceptacleY: receptacleY,
            TrunkNodes: trunkNodes,
            WorktreeRays: rays);
    }

    private static void EmitStemSideRays(
        List<DandelionWorktreeRayLayout> rays,
        List<(GitWorktreeEntry Worktree, bool OffWindow)> items,
        double centerX,
        double anchorY,
        double width,
        bool placeRight)
    {
        if (items.Count == 0)
            return;

        var direction = placeRight ? 1.0 : -1.0;
        var maxReach = Math.Max(64.0, (width * 0.5) - HorizontalEdgeMargin - 16.0);
        var baseReach = Math.Min(maxReach, Math.Max(74.0, width * 0.34));
        var centerSlot = (items.Count - 1) * 0.5;

        for (var slot = 0; slot < items.Count; slot++)
        {
            var (wt, offWindow) = items[slot];
            var verticalOffset = (slot - centerSlot) * StemSlotStepY;
            // Subtle horizontal stagger when multiple worktrees share the same side.
            var stagger = (slot % 2 == 1) ? -14.0 : 0.0;
            var reachX = Math.Clamp(baseReach + stagger, 58.0, maxReach);

            var endX = Math.Clamp(
                centerX + direction * reachX,
                HorizontalEdgeMargin + 14.0,
                width - HorizontalEdgeMargin - 14.0);
            var endY = Math.Round(anchorY + verticalOffset, 1);

            var start = new DandelionPoint(centerX, anchorY);
            var control = new DandelionPoint(
                Math.Round(centerX + direction * reachX * 0.45, 1),
                Math.Round(anchorY + verticalOffset * 0.72, 1));
            var end = new DandelionPoint(Math.Round(endX, 1), endY);

            // Place label cleanly ABOVE the seed dot, aligned toward the outer edge so it stays clear of the stem and dot.
            var labelAnchor = new DandelionPoint(end.X, Math.Max(8.0, end.Y - 14.0));

            var dots = SampleQuadraticDots(start, control, end, Math.Min(wt.AheadCount, 3));
            rays.Add(new DandelionWorktreeRayLayout(
                Worktree: wt,
                Start: start,
                Control: control,
                End: end,
                LabelAnchor: labelAnchor,
                LabelAlignRight: placeRight,
                LabelCentered: false,
                IsCrown: false,
                IsOffWindowBase: offWindow,
                AheadDots: dots));
        }
    }

    private static void AddToGroup(
        Dictionary<int, List<(GitWorktreeEntry Worktree, bool OffWindow)>> groups,
        int index,
        (GitWorktreeEntry Worktree, bool OffWindow) item)
    {
        if (!groups.TryGetValue(index, out var list))
        {
            list = [];
            groups[index] = list;
        }
        list.Add(item);
    }

    private static int GetMaxSideSlotCount(
        Dictionary<int, List<(GitWorktreeEntry Worktree, bool OffWindow)>> groups,
        int index)
    {
        if (!groups.TryGetValue(index, out var list) || list.Count == 0)
            return 0;
        return (list.Count + 1) / 2;
    }

    private static bool HasBothSides(
        Dictionary<int, List<(GitWorktreeEntry Worktree, bool OffWindow)>> groups,
        int index)
        => groups.TryGetValue(index, out var list) && list.Count >= 2;

    private static double ComputeCrownAngleDegrees(int index, int count)
    {
        if (count <= 1)
            return 0.0;

        var maxSpan = count switch
        {
            2 => 36.0,
            3 => 56.0,
            4 => 66.0,
            _ => 74.0
        };

        var t = (double)index / (count - 1);
        return -maxSpan + t * (2.0 * maxSpan);
    }

    private static IReadOnlyList<DandelionPoint> SampleQuadraticDots(
        DandelionPoint p0,
        DandelionPoint p1,
        DandelionPoint p2,
        int count)
    {
        if (count <= 0)
            return [];

        var dots = new List<DandelionPoint>(count);
        for (var i = 1; i <= count; i++)
        {
            var t = 0.28 + 0.48 * ((double)i / (count + 1));
            var inv = 1.0 - t;
            var x = inv * inv * p0.X + 2.0 * inv * t * p1.X + t * t * p2.X;
            var y = inv * inv * p0.Y + 2.0 * inv * t * p1.Y + t * t * p2.Y;
            dots.Add(new DandelionPoint(Math.Round(x, 1), Math.Round(y, 1)));
        }

        return dots;
    }
}
