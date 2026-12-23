namespace LLMGateway.App;

public static class SidebarGitDandelionLayout
{
    private const double MinCanvasWidth = 280.0;
    private const double TopPadding = 44.0;
    private const double BottomPadding = 36.0;
    private const double TrunkStepY = 44.0;
    private const double BaseCrownRadius = 86.0;
    private const double OuterRingBonus = 26.0;
    private const double HorizontalEdgeMargin = 20.0;

    public static GitDandelionLayoutResult Compute(GitDandelionSnapshot snapshot, double viewportWidthDip)
    {
        var width = Math.Max(MinCanvasWidth, double.IsFinite(viewportWidthDip) ? viewportWidthDip : 360.0);
        var centerX = Math.Round(width * 0.5, 1);

        var trunkIndexBySha = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < snapshot.TrunkCommits.Count; i++)
            trunkIndexBySha[snapshot.TrunkCommits[i].Sha] = i;

        var crownWorktrees = new List<GitWorktreeEntry>();
        var stemWorktrees = new List<(GitWorktreeEntry Worktree, int TrunkIndex, bool OffWindow)>();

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
                stemWorktrees.Add((wt, trunkIdx, OffWindow: false));
            }
            else
            {
                var fallbackIndex = Math.Max(0, snapshot.TrunkCommits.Count - 1);
                stemWorktrees.Add((wt, fallbackIndex, OffWindow: true));
            }
        }

        var hasTwoRings = crownWorktrees.Count > 5;
        var maxCrownRadius = Math.Min(
            BaseCrownRadius + (hasTwoRings ? OuterRingBonus : 0) + 18.0,
            Math.Max(68.0, (width * 0.5) - HorizontalEdgeMargin - 24.0));
        var receptacleY = Math.Round(TopPadding + maxCrownRadius + 24.0, 1);

        // Build side-sprouts occupancy per trunk index so trunk commit labels stay clear.
        var occupiedSideByIndex = new Dictionary<int, bool>(); // true = right side occupied
        var rays = new List<DandelionWorktreeRayLayout>(crownWorktrees.Count + stemWorktrees.Count);

        // 1. Crown worktrees radiating upward like a dandelion pappus.
        var crownCount = crownWorktrees.Count;
        for (var i = 0; i < crownCount; i++)
        {
            var wt = crownWorktrees[i];
            var angleDeg = ComputeCrownAngleDegrees(i, crownCount);
            var angleRad = angleDeg * Math.PI / 180.0;

            var aheadBonus = Math.Min(wt.AheadCount, 5) * 4.5;
            var ringBonus = hasTwoRings && (i % 2 == 1) ? OuterRingBonus : 0.0;
            var desiredRadius = BaseCrownRadius + ringBonus + aheadBonus;
            var radius = Math.Min(desiredRadius, maxCrownRadius);

            var endX = Math.Clamp(
                centerX + Math.Sin(angleRad) * radius,
                HorizontalEdgeMargin + 14.0,
                width - HorizontalEdgeMargin - 14.0);
            var endY = Math.Max(TopPadding, receptacleY - Math.Cos(angleRad) * radius);

            // Gentle outward bow for organic dandelion curve.
            var midX = (centerX + endX) * 0.5;
            var midY = (receptacleY + endY) * 0.5;
            var bow = Math.Sin(angleRad) * 14.0;
            var control = new DandelionPoint(Math.Round(midX + bow, 1), Math.Round(midY - 6.0, 1));
            var start = new DandelionPoint(centerX, receptacleY);
            var end = new DandelionPoint(Math.Round(endX, 1), Math.Round(endY, 1));

            var isCentered = Math.Abs(angleDeg) < 12.0;
            var alignRight = !isCentered && angleDeg < 0;
            var labelAnchor = isCentered
                ? new DandelionPoint(end.X, Math.Max(14.0, end.Y - 22.0))
                : alignRight
                    ? new DandelionPoint(Math.Max(HorizontalEdgeMargin, end.X - 14.0), end.Y)
                    : new DandelionPoint(Math.Min(width - HorizontalEdgeMargin, end.X + 14.0), end.Y);

            var dots = SampleQuadraticDots(start, control, end, Math.Min(wt.AheadCount, 4));
            rays.Add(new DandelionWorktreeRayLayout(
                Worktree: wt,
                Start: start,
                Control: control,
                End: end,
                LabelAnchor: labelAnchor,
                LabelAlignRight: alignRight,
                LabelCentered: isCentered,
                IsCrown: true,
                IsOffWindowBase: false,
                AheadDots: dots));
        }

        // 2. Stale worktrees sprouting from older trunk commits.
        var stemSideCounter = 0;
        foreach (var (wt, trunkIdx, offWindow) in stemWorktrees)
        {
            var anchorY = Math.Round(receptacleY + trunkIdx * TrunkStepY, 1);
            var placeRight = (stemSideCounter++ % 2) == 0;
            occupiedSideByIndex[trunkIdx] = placeRight;

            var reachX = Math.Min(78.0 + Math.Min(wt.AheadCount, 4) * 5.0, (width * 0.5) - HorizontalEdgeMargin - 16.0);
            var direction = placeRight ? 1.0 : -1.0;
            var endX = Math.Clamp(
                centerX + direction * reachX,
                HorizontalEdgeMargin + 14.0,
                width - HorizontalEdgeMargin - 14.0);
            var endY = anchorY - 12.0;

            var start = new DandelionPoint(centerX, anchorY);
            var control = new DandelionPoint(Math.Round(centerX + direction * reachX * 0.55, 1), Math.Round(anchorY - 2.0, 1));
            var end = new DandelionPoint(Math.Round(endX, 1), Math.Round(endY, 1));

            var labelAnchor = placeRight
                ? new DandelionPoint(Math.Min(width - HorizontalEdgeMargin, end.X + 12.0), end.Y)
                : new DandelionPoint(Math.Max(HorizontalEdgeMargin, end.X - 12.0), end.Y);

            var dots = SampleQuadraticDots(start, control, end, Math.Min(wt.AheadCount, 3));
            rays.Add(new DandelionWorktreeRayLayout(
                Worktree: wt,
                Start: start,
                Control: control,
                End: end,
                LabelAnchor: labelAnchor,
                LabelAlignRight: !placeRight,
                LabelCentered: false,
                IsCrown: false,
                IsOffWindowBase: offWindow,
                AheadDots: dots));
        }

        // 3. Historical main trunk nodes descending from receptacle.
        var trunkNodes = new List<DandelionTrunkNodeLayout>(snapshot.TrunkCommits.Count);
        for (var i = 0; i < snapshot.TrunkCommits.Count; i++)
        {
            var y = Math.Round(receptacleY + i * TrunkStepY, 1);
            var labelOnLeft = occupiedSideByIndex.TryGetValue(i, out var rightOccupied) && rightOccupied;
            trunkNodes.Add(new DandelionTrunkNodeLayout(
                Commit: snapshot.TrunkCommits[i],
                X: centerX,
                Y: y,
                IsMainHead: i == 0,
                LabelOnLeft: labelOnLeft));
        }

        var lastTrunkY = trunkNodes.Count > 0 ? trunkNodes[^1].Y : receptacleY;
        var canvasHeight = Math.Round(lastTrunkY + BottomPadding, 1);

        return new GitDandelionLayoutResult(
            CanvasWidth: width,
            CanvasHeight: canvasHeight,
            ReceptacleX: centerX,
            ReceptacleY: receptacleY,
            TrunkNodes: trunkNodes,
            WorktreeRays: rays);
    }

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
            var t = 0.25 + 0.55 * ((double)i / (count + 1));
            var inv = 1.0 - t;
            var x = inv * inv * p0.X + 2.0 * inv * t * p1.X + t * t * p2.X;
            var y = inv * inv * p0.Y + 2.0 * inv * t * p1.Y + t * t * p2.Y;
            dots.Add(new DandelionPoint(Math.Round(x, 1), Math.Round(y, 1)));
        }

        return dots;
    }
}
