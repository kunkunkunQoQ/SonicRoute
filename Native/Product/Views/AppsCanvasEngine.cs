using System;
using System.Collections.Generic;
using SonicRoute.Core;
using SonicRoute.Core.Interop;
using SonicRoute.Native.Audio;
using SonicRoute.Native.Ui;
#if SONICROUTE_PHONE
using SonicRoute.AndroidAudio;
#endif

namespace SonicRoute.Native.Product.Views;

internal enum CanvasWireKind { NativeOutput, CaptureForward, MicrophoneInput }

internal sealed class CanvasDeviceNode
{
    public required string NodeKey;      // "render:<id>" or "capture:<id>"
    public required string DeviceId;
    public required string PreferenceId;
    public required string LayoutKey;    // Stable key persisted in AppCanvasLayout.Devices
    public required Flow Flow;
    public UiIcon Icon;
    public string PrimaryName = "";
    public string SecondaryName = "";
    public string FullTooltip = "";
    public bool IsSystemDefault;
    public bool IsActualWindowsDefault;
    public bool IsPhoneOutput;
    public bool IsHiddenFallback;
    public bool IsAvailable = true;
    public int Volume = 100;
    public bool Muted;
    public UiColor WireColor;
    public float X;
    public float Y;
    public float Width = AppsCanvasMetrics.DeviceNodeWidth;
    public float Height = AppsCanvasMetrics.DeviceNodeHeight;
    public bool IsUserPositioned;
    public bool HasAssignedPosition;

    public UiRect Bounds => new(X, Y, Width, Height);
    public UiPoint PortCenter => new(X, Y + Height * 0.5f);
}

internal sealed class CanvasWireRoute
{
    public UiCubicSegment[]? Curves { get; init; }
    public UiPoint[]? Polyline { get; init; }
    public float CornerRadius { get; init; } = 16f;
    public float ChevronPrevX { get; init; }
    public float ChevronPrevY { get; init; }
    public float ChevronTipX { get; init; }
    public float ChevronTipY { get; init; }
    public bool HasChevron { get; init; }
    public bool IsRouted => Curves is { Length: > 0 } || Polyline is { Length: > 0 };
}

internal struct CanvasWire
{
    public required string Key;
    public required CanvasWireKind Kind;
    public string? SourceKey;
    public CanvasWireRoute? Route;
    public required string DeviceId;
    public float X0, Y0, X1, Y1;
    public UiColor Color;
    public bool Dashed;
    public bool Pending;
    public bool Unavailable;
    public AudioDiagnosticFlags Diagnostic;
    public string? DiagnosticTooltip;
}

internal readonly record struct RememberedNodePosition(float X, float Y, bool UserPositioned);

internal static class AppsCanvasMetrics
{
    public const float AppNodeWidth = 310f;
    public const float DeviceNodeWidth = 242f;
    public const float DeviceNodeHeight = 90f;
    public const float PhoneDeviceNodeHeight = 68f;
    public const float MinZoom = 0.35f;
    public const float MaxZoom = 1.80f;
    public const float DefaultStartX = 28f;
    public const float DefaultStartY = 34f;
    public const float DefaultColumnGap = 96f;
    public const float DefaultDeviceGapX = 22f;
    public const float DefaultDeviceGapY = 12f;
    public const float DefaultSectionGapY = 32f;
    public const float SectionHeaderHeight = 22f;
    public const float CollisionPadX = 10f;
    public const float CollisionPadY = 8f;
    public const float PortRadius = 6f;
    public const float AddPortRadius = 9.5f;
    public const float PortHitRadius = 15f;
    public const float DragThresholdDip = 6f;
    public const float NodeCornerRadius = 12f;
}

/// <summary>
/// Unified partitioned, collision-free canvas layout engine.
/// Handles initial arrangement, auto-arrange, reset, dynamic device addition/removal,
/// phone connect/disconnect, microphone toggle, and app node height changes with one rule set:
/// Playback occupies the upper-right partition; Microphone occupies the lower-right partition
/// strictly below Playback's actual dynamic boundary; user-positioned nodes are always preserved.
/// </summary>
internal static class AppsCanvasLayoutEngine
{
    public static bool Overlaps(UiRect a, UiRect b, float padX = AppsCanvasMetrics.CollisionPadX, float padY = AppsCanvasMetrics.CollisionPadY)
    {
        return a.X < b.Right + padX && a.Right + padX > b.X
            && a.Y < b.Bottom + padY && a.Bottom + padY > b.Y;
    }

    public static bool OverlapsAny(UiRect candidate, IReadOnlyList<UiRect> obstacles,
        float padX = AppsCanvasMetrics.CollisionPadX, float padY = AppsCanvasMetrics.CollisionPadY)
    {
        for (int i = 0; i < obstacles.Count; i++)
        {
            if (Overlaps(candidate, obstacles[i], padX, padY))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Finds the highest available collision-free slot in a 1- or 2-column partition starting at zoneTop.
    /// Guaranteed not to overlap any existing obstacle (App Node, Playback nodes, or Microphone nodes).
    /// </summary>
    public static UiPoint FindFreeSlotInPartition(
        float zoneTop,
        float col1X,
        float col2X,
        int maxCols,
        float width,
        float height,
        IReadOnlyList<UiRect> obstacles)
    {
        float FindYInColumn(float colX)
        {
            float y = zoneTop;
            // Walk downward past every blocking obstacle until the slot is strictly clear.
            for (int guard = 0; guard <= obstacles.Count + 2; guard++)
            {
                var cand = new UiRect(colX, y, width, height);
                bool bumped = false;
                for (int i = 0; i < obstacles.Count; i++)
                {
                    var obs = obstacles[i];
                    if (Overlaps(cand, obs))
                    {
                        float nextY = obs.Bottom + AppsCanvasMetrics.DefaultDeviceGapY;
                        if (nextY > y)
                        {
                            y = nextY;
                            bumped = true;
                        }
                    }
                }
                if (!bumped) break;
            }
            return y;
        }

        float y1 = FindYInColumn(col1X);
        if (maxCols <= 1) return new UiPoint(col1X, y1);
        float y2 = FindYInColumn(col2X);
        return y1 <= y2 + 1f ? new UiPoint(col1X, y1) : new UiPoint(col2X, y2);
    }

    // Keep fixed cards where the user put them. If a taller card, restored
    // device or completed drag would overlap one, use the nearest free edge.
    public static UiPoint NearestFree(UiRect desired, List<UiRect> obstacles)
    {
        if (!OverlapsAny(desired, obstacles, 24, 12)) return new(desired.X, desired.Y);
        UiPoint result = FindFreeSlotInPartition(desired.Y, desired.X, desired.X, 1, desired.Width, desired.Height, obstacles);
        float best = float.MaxValue;
        void Check(float x, float y)
        {
            float distance = (x - desired.X) * (x - desired.X) + (y - desired.Y) * (y - desired.Y);
            if (distance >= best || OverlapsAny(new(x, y, desired.Width, desired.Height), obstacles, 24, 12)) return;
            best = distance; result = new(x, y);
        }
        foreach (var rect in obstacles)
        {
            Check(desired.X, rect.Bottom + 16);
            Check(desired.X, rect.Y - 16 - desired.Height);
            Check(rect.Right + 30, desired.Y);
            Check(rect.X - 30 - desired.Width, desired.Y);
        }
        return result;
    }

    /// <summary>
    /// Single unified layout solver for both full arrangement and incremental dynamic updates.
    /// Returns true if any node's coordinates changed.
    /// </summary>
    public static bool Reconcile(
        ref float appX,
        ref float appY,
        float appHeight,
        ref bool appUserPositioned,
        List<CanvasDeviceNode> renderNodes,
        List<CanvasDeviceNode> captureNodes,
        Func<CanvasDeviceNode, int> renderRank,
        Func<CanvasDeviceNode, int> captureRank,
        bool fullArrange,
        IReadOnlyDictionary<string, RememberedNodePosition>? remembered,
        bool allowTwoColumns = true,
        bool restoreSavedStack = false)
    {
        bool changed = false;

        if (fullArrange)
        {
            float newAppX = AppsCanvasMetrics.DefaultStartX;
            float newAppY = AppsCanvasMetrics.DefaultStartY;
            if (MathF.Abs(appX - newAppX) > 0.1f || MathF.Abs(appY - newAppY) > 0.1f) changed = true;
            appX = newAppX;
            appY = newAppY;
            appUserPositioned = false;

            float col1X = appX + AppsCanvasMetrics.AppNodeWidth + AppsCanvasMetrics.DefaultColumnGap;
            float renderTop = AppsCanvasMetrics.DefaultStartY;

            // Read roles across each row before moving down. Unused phone outputs start their own row.
            var sortedRender = SortByRank(renderNodes, renderRank);
            int renderCols = allowTwoColumns && sortedRender.Count > 4 ? 2 : 1;
            int firstOptionalPhone = sortedRender.FindIndex(n => n.IsPhoneOutput && renderRank(n) > 1);
            changed |= PlaceSortedRows(sortedRender, col1X, renderTop, renderCols, firstOptionalPhone);

            // Gently center short playback column against App Node only when there is no Mic section below.
            if (sortedRender.Count > 0 && captureNodes.Count == 0 && renderCols == 1)
            {
                float rBottom = MaxBottom(sortedRender);
                float rSpan = rBottom - renderTop;
                if (rSpan < appHeight)
                {
                    float shift = MathF.Floor((appHeight - rSpan) * 0.5f);
                    if (shift > 1f)
                    {
                        for (int i = 0; i < sortedRender.Count; i++) sortedRender[i].Y += shift;
                        changed = true;
                    }
                }
            }

            // Reorder list cleanly to match arranged order so top-to-bottom traversal is coherent.
            renderNodes.Clear();
            renderNodes.AddRange(sortedRender);

            // Microphone partition: strictly below Playback partition's actual dynamic bottom boundary.
            if (captureNodes.Count > 0)
            {
                float playbackBottom = sortedRender.Count > 0
                    ? MaxBottom(sortedRender)
                    : renderTop - AppsCanvasMetrics.DefaultSectionGapY - AppsCanvasMetrics.SectionHeaderHeight;
                float micZoneTop = sortedRender.Count > 0
                    ? playbackBottom + AppsCanvasMetrics.DefaultSectionGapY + AppsCanvasMetrics.SectionHeaderHeight
                    : renderTop;

                var sortedCapture = SortByRank(captureNodes, captureRank);
                int capCols = allowTwoColumns && sortedCapture.Count > 4 ? 2 : 1;
                changed |= PlaceSortedRows(sortedCapture, col1X, micZoneTop, capCols);
                captureNodes.Clear();
                captureNodes.AddRange(sortedCapture);
            }

            return changed;
        }

        // === Incremental Dynamic Reconcile ===
        // 1. App Node is always an obstacle with its real current height (including dynamic forwarding rows).
        var liveAppRect = new UiRect(appX, appY, AppsCanvasMetrics.AppNodeWidth, appHeight);
        var obstacles = new List<UiRect>(renderNodes.Count + captureNodes.Count + 2) { liveAppRect };

        HashSet<CanvasDeviceNode>? restoredStack = restoreSavedStack ? new() : null;
        bool IsLocked(CanvasDeviceNode n) => n.HasAssignedPosition
            && (n.IsUserPositioned || restoredStack?.Contains(n) == true);

        // 2. Preserve a saved stack when opening the canvas, including the cards underneath it.
        //    During ordinary device reconnects, restore remembered manual positions only if clear.
        void LockPinnedNodes(List<CanvasDeviceNode> list)
        {
            for (int i = 0; i < list.Count; i++)
            {
                var n = list[i];
                if (n.HasAssignedPosition && n.IsUserPositioned)
                {
                    obstacles.Add(n.Bounds);
                }
                else if (!n.HasAssignedPosition && remembered != null
                    && remembered.TryGetValue(n.LayoutKey, out var rem) && (restoreSavedStack || rem.UserPositioned))
                {
                    var cand = new UiRect(rem.X, rem.Y, n.Width, n.Height);
                    if (restoreSavedStack || !OverlapsAny(cand, obstacles))
                    {
                        n.X = rem.X;
                        n.Y = rem.Y;
                        n.IsUserPositioned = rem.UserPositioned;
                        n.HasAssignedPosition = true;
                        obstacles.Add(cand);
                        restoredStack?.Add(n);
                        changed = true;
                    }
                }
            }
        }
        LockPinnedNodes(renderNodes);
        LockPinnedNodes(captureNodes);

        // Compute stable right-hand column X anchor without jittering existing auto-arranged nodes.
        float anchorCol1X = ComputeStableColumnX(liveAppRect, renderNodes, captureNodes);
        float anchorCol2X = anchorCol1X + AppsCanvasMetrics.DeviceNodeWidth + AppsCanvasMetrics.DefaultDeviceGapX;
        float rZoneTop = AppsCanvasMetrics.DefaultStartY;

        // 3. Playback Partition (Flow.Render, strictly upper right zone)
        var renderNeedsPlace = new List<CanvasDeviceNode>();
        for (int i = 0; i < renderNodes.Count; i++)
        {
            var n = renderNodes[i];
            if (IsLocked(n)) continue;

            if (n.HasAssignedPosition && !OverlapsAny(n.Bounds, obstacles))
            {
                // Existing auto-placed playback node is still clean and collision-free: keep in place!
                obstacles.Add(n.Bounds);
            }
            else
            {
                renderNeedsPlace.Add(n);
            }
        }

        if (renderNeedsPlace.Count > 0)
        {
            int renderCols = renderNodes.Count > 4 ? 2 : 1;
            var ranked = SortByRank(renderNeedsPlace, renderRank);
            for (int i = 0; i < ranked.Count; i++)
            {
                var n = ranked[i];
                // If reconnecting with a remembered auto position that is still clean & in upper zone, restore it.
                if (!n.HasAssignedPosition && remembered != null
                    && remembered.TryGetValue(n.LayoutKey, out var rem) && !rem.UserPositioned)
                {
                    var cand = new UiRect(rem.X, rem.Y, n.Width, n.Height);
                    if (rem.Y >= rZoneTop - 1f && !OverlapsAny(cand, obstacles))
                    {
                        n.X = rem.X;
                        n.Y = rem.Y;
                        n.IsUserPositioned = false;
                        n.HasAssignedPosition = true;
                        obstacles.Add(cand);
                        changed = true;
                        continue;
                    }
                }

                var pt = FindFreeSlotInPartition(rZoneTop, anchorCol1X, anchorCol2X, renderCols, n.Width, n.Height, obstacles);
                if (!n.HasAssignedPosition || MathF.Abs(n.X - pt.X) > 0.1f || MathF.Abs(n.Y - pt.Y) > 0.1f) changed = true;
                n.X = pt.X;
                n.Y = pt.Y;
                n.IsUserPositioned = false;
                n.HasAssignedPosition = true;
                obstacles.Add(n.Bounds);
            }
        }

        // 4. Compute dynamic Playback partition bottom boundary (never uses fixed Y or guessed device count!).
        bool hasRenderInBand = false;
        float renderBandBottom = rZoneTop;
        for (int i = 0; i < renderNodes.Count; i++)
        {
            var n = renderNodes[i];
            // Include all auto-placed render nodes, plus any pinned render node overlapping the right device columns.
            bool inRightBand = !n.IsUserPositioned || (n.X + n.Width > anchorCol1X - 24f && n.X < anchorCol2X + AppsCanvasMetrics.DeviceNodeWidth + 60f);
            if (!inRightBand) continue;
            float b = n.Y + n.Height;
            if (!hasRenderInBand || b > renderBandBottom)
            {
                renderBandBottom = b;
                hasRenderInBand = true;
            }
        }

        float dynamicMicZoneTop = hasRenderInBand
            ? renderBandBottom + AppsCanvasMetrics.DefaultSectionGapY + AppsCanvasMetrics.SectionHeaderHeight
            : rZoneTop;

        // 5. Microphone Partition (Flow.Capture, strictly below Playback partition)
        if (captureNodes.Count > 0)
        {
            // Check whether existing auto-placed Capture nodes are still cleanly below dynamicMicZoneTop and non-overlapping.
            bool autoCaptureNeedsRepack = false;
            float minExistingAutoCapY = float.MaxValue;
            int existingAutoCapCount = 0;

            var probeObstacles = new List<UiRect>(obstacles);
            for (int i = 0; i < captureNodes.Count; i++)
            {
                var n = captureNodes[i];
                if (IsLocked(n)) continue;
                if (!n.HasAssignedPosition) continue;
                existingAutoCapCount++;
                if (n.Y < minExistingAutoCapY) minExistingAutoCapY = n.Y;
                if (n.Y < dynamicMicZoneTop - 1f || OverlapsAny(n.Bounds, probeObstacles))
                {
                    autoCaptureNeedsRepack = true;
                    break;
                }
                probeObstacles.Add(n.Bounds);
            }

            // If Playback shrank substantially (e.g. phone disconnected), smoothly pull auto-placed Mic nodes up so no giant void remains.
            if (!autoCaptureNeedsRepack && existingAutoCapCount > 0 && minExistingAutoCapY > dynamicMicZoneTop + 72f)
                autoCaptureNeedsRepack = true;

            int capCols = captureNodes.Count > 4 ? 2 : 1;

            if (autoCaptureNeedsRepack)
            {
                // Repack ONLY auto-placed capture nodes starting at dynamicMicZoneTop; user-pinned capture nodes stay locked in obstacles!
                var autoCaps = new List<CanvasDeviceNode>();
                for (int i = 0; i < captureNodes.Count; i++)
                {
                    if (!IsLocked(captureNodes[i]))
                        autoCaps.Add(captureNodes[i]);
                }
                autoCaps.Sort((a, b) =>
                {
                    int ha = a.HasAssignedPosition ? 0 : 1;
                    int hb = b.HasAssignedPosition ? 0 : 1;
                    if (ha != hb) return ha.CompareTo(hb);
                    if (ha == 0)
                    {
                        int yc = a.Y.CompareTo(b.Y);
                        if (MathF.Abs(a.Y - b.Y) > 4f) return yc;
                        return a.X.CompareTo(b.X);
                    }
                    return captureRank(a).CompareTo(captureRank(b));
                });

                for (int i = 0; i < autoCaps.Count; i++)
                {
                    var n = autoCaps[i];
                    var pt = FindFreeSlotInPartition(dynamicMicZoneTop, anchorCol1X, anchorCol2X, capCols, n.Width, n.Height, obstacles);
                    if (!n.HasAssignedPosition || MathF.Abs(n.X - pt.X) > 0.1f || MathF.Abs(n.Y - pt.Y) > 0.1f) changed = true;
                    n.X = pt.X;
                    n.Y = pt.Y;
                    n.IsUserPositioned = false;
                    n.HasAssignedPosition = true;
                    obstacles.Add(n.Bounds);
                }
            }
            else
            {
                // Existing auto-placed capture nodes are already clean: keep them and only place newly arrived / reconnecting capture nodes!
                var capNeedsPlace = new List<CanvasDeviceNode>();
                for (int i = 0; i < captureNodes.Count; i++)
                {
                    var n = captureNodes[i];
                    if (IsLocked(n)) continue;
                    if (n.HasAssignedPosition)
                        obstacles.Add(n.Bounds);
                    else
                        capNeedsPlace.Add(n);
                }

                if (capNeedsPlace.Count > 0)
                {
                    var ranked = SortByRank(capNeedsPlace, captureRank);
                    for (int i = 0; i < ranked.Count; i++)
                    {
                        var n = ranked[i];
                        if (remembered != null && remembered.TryGetValue(n.LayoutKey, out var rem) && !rem.UserPositioned)
                        {
                            var cand = new UiRect(rem.X, rem.Y, n.Width, n.Height);
                            if (rem.Y >= dynamicMicZoneTop - 1f && !OverlapsAny(cand, obstacles))
                            {
                                n.X = rem.X;
                                n.Y = rem.Y;
                                n.IsUserPositioned = false;
                                n.HasAssignedPosition = true;
                                obstacles.Add(cand);
                                changed = true;
                                continue;
                            }
                        }

                        var pt = FindFreeSlotInPartition(dynamicMicZoneTop, anchorCol1X, anchorCol2X, capCols, n.Width, n.Height, obstacles);
                        n.X = pt.X;
                        n.Y = pt.Y;
                        n.IsUserPositioned = false;
                        n.HasAssignedPosition = true;
                        obstacles.Add(n.Bounds);
                        changed = true;
                    }
                }
            }
        }

        return changed;
    }

    public static bool TryGetSectionHeaderRect(
        IReadOnlyList<CanvasDeviceNode> partitionNodes,
        IReadOnlyList<CanvasDeviceNode> otherNodes,
        UiRect appRect,
        out UiRect headerRect)
    {
        headerRect = default;
        CanvasDeviceNode? best = null;
        float bestGap = float.PositiveInfinity;
        for (int i = 0; i < partitionNodes.Count; i++)
        {
            var node = partitionNodes[i];
            if (!node.HasAssignedPosition) continue;

            // Pick the nearest column first, then the uppermost card in that column.
            float gap = MathF.Max(0f, MathF.Max(appRect.X - node.Bounds.Right, node.X - appRect.Right));
            if (best != null && (gap > bestGap || gap == bestGap &&
                (node.Y > best.Y || node.Y == best.Y && node.X >= best.X))) continue;

            var label = new UiRect(node.X + 2f, node.Y - AppsCanvasMetrics.SectionHeaderHeight, node.Width, 18f);
            if (Overlaps(label, appRect, 2f, 2f) ||
                HeaderOverlapsNodes(label, partitionNodes) || HeaderOverlapsNodes(label, otherNodes))
                continue;

            best = node;
            bestGap = gap;
            headerRect = label;
        }
        return best != null;
    }

    private static bool HeaderOverlapsNodes(UiRect label, IReadOnlyList<CanvasDeviceNode> nodes)
    {
        for (int i = 0; i < nodes.Count; i++)
            if (nodes[i].HasAssignedPosition && Overlaps(label, nodes[i].Bounds, 2f, 2f))
                return true;
        return false;
    }

    private static float ComputeStableColumnX(UiRect appRect, IReadOnlyList<CanvasDeviceNode> renderNodes, IReadOnlyList<CanvasDeviceNode> captureNodes)
    {
        float minAutoX = float.MaxValue;
        for (int i = 0; i < renderNodes.Count; i++)
        {
            var n = renderNodes[i];
            if (n.HasAssignedPosition && !n.IsUserPositioned && n.X >= appRect.Right + 24f && n.X < minAutoX)
                minAutoX = n.X;
        }
        if (minAutoX < float.MaxValue) return minAutoX;
        for (int i = 0; i < captureNodes.Count; i++)
        {
            var n = captureNodes[i];
            if (n.HasAssignedPosition && !n.IsUserPositioned && n.X >= appRect.Right + 24f && n.X < minAutoX)
                minAutoX = n.X;
        }
        if (minAutoX < float.MaxValue) return minAutoX;
        return MathF.Max(
            AppsCanvasMetrics.DefaultStartX + AppsCanvasMetrics.AppNodeWidth + AppsCanvasMetrics.DefaultColumnGap,
            appRect.Right + AppsCanvasMetrics.DefaultColumnGap);
    }

    private static float MaxBottom(IReadOnlyList<CanvasDeviceNode> nodes)
    {
        float max = float.MinValue;
        for (int i = 0; i < nodes.Count; i++)
        {
            float b = nodes[i].Y + nodes[i].Height;
            if (b > max) max = b;
        }
        return max;
    }

    private static bool PlaceSortedRows(List<CanvasDeviceNode> nodes, float firstX, float y, int columns, int rowBreak = -1)
    {
        bool changed = false;
        int column = 0;
        float rowHeight = 0f;
        float columnPitch = AppsCanvasMetrics.DeviceNodeWidth + AppsCanvasMetrics.DefaultDeviceGapX;
        for (int i = 0; i < nodes.Count; i++)
        {
            var n = nodes[i];
            float x = firstX + column * columnPitch;
            if (!n.HasAssignedPosition || MathF.Abs(n.X - x) > 0.1f || MathF.Abs(n.Y - y) > 0.1f) changed = true;
            n.X = x;
            n.Y = y;
            n.IsUserPositioned = false;
            n.HasAssignedPosition = true;

            rowHeight = MathF.Max(rowHeight, n.Height);
            column++;
            if (column == columns || i + 1 == rowBreak)
            {
                y += rowHeight + AppsCanvasMetrics.DefaultDeviceGapY;
                column = 0;
                rowHeight = 0f;
            }
        }
        return changed;
    }

    private static List<CanvasDeviceNode> SortByRank(IReadOnlyList<CanvasDeviceNode> source, Func<CanvasDeviceNode, int> rank)
    {
        var ranked = new List<(CanvasDeviceNode Node, int Rank)>(source.Count);
        for (int i = 0; i < source.Count; i++)
            ranked.Add((source[i], rank(source[i])));
        ranked.Sort((a, b) =>
        {
            int r = a.Rank.CompareTo(b.Rank);
            if (r != 0) return r;
            int name = StringComparer.CurrentCultureIgnoreCase.Compare(a.Node.PrimaryName, b.Node.PrimaryName);
            return name != 0 ? name : StringComparer.OrdinalIgnoreCase.Compare(a.Node.DeviceId, b.Node.DeviceId);
        });
        var result = new List<CanvasDeviceNode>(source.Count);
        for (int i = 0; i < ranked.Count; i++) result.Add(ranked[i].Node);
        return result;
    }
}

/// <summary>
/// Pure geometric tiered wire router:
/// 1) Direct S-curve cubic Bézier whenever clear of cards (with hysteresis to avoid drag flicker);
/// 2) Smooth C1/G1 2- or 3-segment obstacle-avoiding Bézier arch centered in corridors with parallel lane spacing;
/// 3) Enhanced 4-direction orthogonal A* fallback (corridor midlines, fair target-entry turn cost, no 180° spikes) rendered with large circular-arc corners.
/// </summary>
internal sealed class CanvasWireRouter
{
    private const float TriggerPadLeft = 7f;
    private const float TriggerPadRight = 8f;
    private const float TriggerPadY = 5f;
    private const float ExitPadLeft = 11f;
    private const float ExitPadRight = 12f;
    private const float ExitPadY = 9f;

    private const float SmoothHardLeft = 9f;
    private const float SmoothHardRight = 11f;
    private const float SmoothHardY = 8f;
    private const float SmoothPrefLeft = 16f;
    private const float SmoothPrefRight = 18f;
    private const float SmoothPrefY = 14f;

    private const float AStarHardLeft = 8f;
    private const float AStarHardRight = 10f;
    private const float AStarHardY = 7f;
    private const float AStarSoftLeft = 16f;
    private const float AStarSoftRight = 18f;
    private const float AStarSoftY = 14f;

    private const float ArchClearY = 18f;
    private const float LaneStep = 9.5f;
    private const float TurnPenalty = 24f;
    private const float CornerRadiusDefault = 16f;

    private const byte DirRight = 0;
    private const byte DirLeft = 1;
    private const byte DirUp = 2;
    private const byte DirDown = 3;

    private readonly record struct LaneSpan(float Start, float End, float Coord);
    private readonly record struct PolySegment(float Ax, float Ay, float Bx, float By);

    private readonly struct PlacedWire
    {
        public readonly int WireIndex;
        public readonly float X0, Y0, X1, Y1;
        public readonly int Offset;
        public readonly int Count;

        public PlacedWire(int wireIndex, float x0, float y0, float x1, float y1, int offset, int count)
        {
            WireIndex = wireIndex;
            X0 = x0; Y0 = y0; X1 = x1; Y1 = y1;
            Offset = offset;
            Count = count;
        }
    }

    // Reusable scratch buffers to keep node-dragging allocations minimal.
    private readonly List<PolySegment> _placedSegs = new(256);
    private readonly List<PlacedWire> _placedWires = new(24);
    private readonly List<LaneSpan> _usedHLanes = new(16);
    private readonly List<LaneSpan> _usedVLanes = new(16);
    private readonly List<int> _blockedOrder = new(16);
    private readonly List<int> _blockingCards = new(8);
    private readonly List<UiRect> _midCards = new(16);
    private readonly List<float> _candYs = new(24);
    private readonly List<float> _candLeftXs = new(8);
    private readonly List<float> _candRightXs = new(8);
    private readonly List<UiPoint> _sampleScratch = new(64);
    private readonly List<UiPoint> _bestSampleScratch = new(64);
    private readonly List<float> _gridXs = new(64);
    private readonly List<float> _gridYs = new(64);
    private readonly PriorityQueue<(int X, int Y, byte Dir, float G), float> _astarQueue = new(256);
    private readonly Dictionary<(int X, int Y, byte Dir), float> _astarCost = new(256);
    private readonly Dictionary<(int X, int Y, byte Dir), (int X, int Y, byte Dir)> _astarPrev = new(256);

    public void RouteBatch(
        IReadOnlyList<UiRect> cards,
        IReadOnlyList<CanvasWire> wires,
        ReadOnlySpan<bool> wasRouted,
        CanvasWireRoute?[] results)
    {
        _placedSegs.Clear();
        _placedWires.Clear();
        _usedHLanes.Clear();
        _usedVLanes.Clear();
        _blockedOrder.Clear();

        int count = wires.Count;
        for (int i = 0; i < count; i++)
        {
            results[i] = null;
            var w = wires[i];
            FindEndpointCards(cards, w, out int srcIdx, out int dstIdx);
            CanvasWireGeometryCache.ComputeControlPoints(w.X0, w.Y0, w.X1, w.Y1, out float cx1, out float cy1, out float cx2, out float cy2);

            bool prevRouted = i < wasRouted.Length && wasRouted[i];
            if (IsDirectCubicBlocked(w, cx1, cy1, cx2, cy2, cards, srcIdx, dstIdx, prevRouted))
            {
                _blockedOrder.Add(i);
            }
            else
            {
                // Register direct curves first so routed wires avoid crossing primary/direct routes when possible.
                RecordDirectWire(i, w, cx1, cy1, cx2, cy2);
            }
        }

        if (_blockedOrder.Count == 0) return;

        // Deterministic concentric nesting order: wires closest vertically to their blocking cards take inner lanes
        // first so outer wires wrap cleanly around them without crossing on either top or bottom arches.
        float ObstacleMidY(CanvasWire w)
        {
            float sum = 0f;
            int hits = 0;
            float loX = MathF.Min(w.X0, w.X1) + 4f, hiX = MathF.Max(w.X0, w.X1) - 4f;
            for (int c = 0; c < cards.Count; c++)
            {
                var card = cards[c];
                if (card.Right > loX && card.X < hiX)
                {
                    sum += card.CenterY;
                    hits++;
                }
            }
            if (hits > 0) return sum / hits;
            if (cards.Count == 0) return (w.Y0 + w.Y1) * 0.5f;
            for (int c = 0; c < cards.Count; c++) sum += cards[c].CenterY;
            return sum / cards.Count;
        }

        _blockedOrder.Sort((a, b) =>
        {
            var wa = wires[a];
            var wb = wires[b];
            float da = MathF.Abs((wa.Y0 + wa.Y1) * 0.5f - ObstacleMidY(wa));
            float db = MathF.Abs((wb.Y0 + wb.Y1) * 0.5f - ObstacleMidY(wb));
            if (MathF.Abs(da - db) > 2f) return da.CompareTo(db);
            int c = wa.Y0.CompareTo(wb.Y0);
            if (MathF.Abs(wa.Y0 - wb.Y0) > 2f) return c;
            return StringComparer.Ordinal.Compare(wa.Key, wb.Key);
        });

        for (int k = 0; k < _blockedOrder.Count; k++)
        {
            int idx = _blockedOrder[k];
            var w = wires[idx];
            FindEndpointCards(cards, w, out int srcIdx, out int dstIdx);

            CanvasWireRoute? route = TryRouteSmooth(idx, w, cards, srcIdx, dstIdx);
            if (route == null)
                route = TryRouteOrthogonalAStar(idx, w, cards, srcIdx, dstIdx);
            results[idx] = route;
        }
    }

    private static void FindEndpointCards(IReadOnlyList<UiRect> cards, CanvasWire w, out int srcIdx, out int dstIdx)
    {
        srcIdx = -1;
        dstIdx = -1;
        for (int i = 0; i < cards.Count; i++)
        {
            var c = cards[i];
            if (srcIdx < 0 && MathF.Abs(c.Right - w.X0) <= 3.5f && w.Y0 >= c.Y - 3.5f && w.Y0 <= c.Bottom + 3.5f)
                srcIdx = i;
            if (dstIdx < 0 && MathF.Abs(c.X - w.X1) <= 3.5f && w.Y1 >= c.Y - 3.5f && w.Y1 <= c.Bottom + 3.5f)
                dstIdx = i;
        }
    }

    private static bool IsInEndpointPortZone(UiRect c, bool isSrc, bool isDst, CanvasWire w, float x, float y)
    {
        if (isSrc && x >= c.Right - 0.5f && x <= c.Right + 24f && MathF.Abs(y - w.Y0) <= 22f)
            return true;
        if (isDst && x <= c.X + 0.5f && x >= c.X - 24f && MathF.Abs(y - w.Y1) <= 22f)
            return true;
        return false;
    }

    private static bool PointHitsCard(
        UiRect c, bool isSrc, bool isDst, CanvasWire w,
        float x, float y, float padLeft, float padRight, float padY)
    {
        if (IsInEndpointPortZone(c, isSrc, isDst, w, x, y))
            return x > c.X + 0.5f && x < c.Right - 0.5f && y > c.Y + 0.5f && y < c.Bottom - 0.5f;
        return x > c.X - padLeft && x < c.Right + padRight && y > c.Y - padY && y < c.Bottom + padY;
    }

    private static bool IsDirectCubicBlocked(
        CanvasWire w, float cx1, float cy1, float cx2, float cy2,
        IReadOnlyList<UiRect> cards, int srcIdx, int dstIdx, bool prevRouted)
    {
        float minForward = prevRouted ? 36f : 28f;
        if (w.X1 < w.X0 + minForward) return true;

        float padL = prevRouted ? ExitPadLeft : TriggerPadLeft;
        float padR = prevRouted ? ExitPadRight : TriggerPadRight;
        float padY = prevRouted ? ExitPadY : TriggerPadY;

        float approxLen = MathF.Abs(w.X1 - w.X0) + MathF.Abs(w.Y1 - w.Y0);
        int steps = Math.Clamp((int)(approxLen / 11f), 24, 96);
        for (int s = 1; s < steps; s++)
        {
            CanvasWireGeometryCache.EvaluateCubic(w.X0, w.Y0, cx1, cy1, cx2, cy2, w.X1, w.Y1, s / (float)steps, out float x, out float y);
            for (int i = 0; i < cards.Count; i++)
            {
                if (PointHitsCard(cards[i], i == srcIdx, i == dstIdx, w, x, y, padL, padR, padY))
                    return true;
            }
        }
        return false;
    }

    private static UiCubicSegment MakeHorizontalCubic(float x0, float y0, float x1, float y1)
    {
        float dx = MathF.Max(1f, x1 - x0);
        float dy = MathF.Abs(y1 - y0);
        float ratio = dy <= dx ? 0.48f : Math.Clamp(0.48f + (dy / dx - 1f) * 0.055f, 0.48f, 0.62f);
        float handle = dy < 1f ? dx * 0.33f : MathF.Min(dx * ratio, 170f);
        return new UiCubicSegment(x0, y0, x0 + handle, y0, x1 - handle, y1, x1, y1);
    }

    private CanvasWireRoute? TryRouteSmooth(int wireIdx, CanvasWire w, IReadOnlyList<UiRect> cards, int srcIdx, int dstIdx)
    {
        if (w.X1 < w.X0 + 36f) return null;

        // 1. Identify blocking obstacle cluster and middle-column cards.
        _blockingCards.Clear();
        _midCards.Clear();
        CanvasWireGeometryCache.ComputeControlPoints(w.X0, w.Y0, w.X1, w.Y1, out float dcx1, out float dcy1, out float dcx2, out float dcy2);
        float approxLen = MathF.Abs(w.X1 - w.X0) + MathF.Abs(w.Y1 - w.Y0);
        int steps = Math.Clamp((int)(approxLen / 12f), 24, 72);
        for (int i = 0; i < cards.Count; i++)
        {
            var c = cards[i];
            if (i != srcIdx && i != dstIdx && c.Right > w.X0 + 4f && c.X < w.X1 - 4f)
                _midCards.Add(c);

            for (int s = 1; s < steps; s++)
            {
                CanvasWireGeometryCache.EvaluateCubic(w.X0, w.Y0, dcx1, dcy1, dcx2, dcy2, w.X1, w.Y1, s / (float)steps, out float x, out float y);
                if (PointHitsCard(c, i == srcIdx, i == dstIdx, w, x, y, ExitPadLeft, ExitPadRight, ExitPadY))
                {
                    _blockingCards.Add(i);
                    break;
                }
            }
        }

        if (_blockingCards.Count == 0 && _midCards.Count == 0) return null;

        float obsMinX = float.MaxValue, obsMaxX = float.MinValue;
        float obsMinY = float.MaxValue, obsMaxY = float.MinValue;
        if (_blockingCards.Count > 0)
        {
            for (int i = 0; i < _blockingCards.Count; i++)
            {
                var c = cards[_blockingCards[i]];
                if (c.X < obsMinX) obsMinX = c.X;
                if (c.Right > obsMaxX) obsMaxX = c.Right;
                if (c.Y < obsMinY) obsMinY = c.Y;
                if (c.Bottom > obsMaxY) obsMaxY = c.Bottom;
            }
        }
        else
        {
            for (int i = 0; i < _midCards.Count; i++)
            {
                var c = _midCards[i];
                if (c.X < obsMinX) obsMinX = c.X;
                if (c.Right > obsMaxX) obsMaxX = c.Right;
                if (c.Y < obsMinY) obsMinY = c.Y;
                if (c.Bottom > obsMaxY) obsMaxY = c.Bottom;
            }
        }

        // Clamp obstacle X envelope strictly inside [w.X0, w.X1] when endpoint cards were flagged.
        obsMinX = MathF.Max(obsMinX, w.X0 + 18f);
        obsMaxX = MathF.Min(obsMaxX, w.X1 - 18f);
        if (obsMaxX <= obsMinX) return null;

        // 2. Gather candidate Y lanes (aligned port levels, above/below cluster, inter-card gaps, and parallel lane nudges).
        _candYs.Clear();
        void AddY(float y)
        {
            for (int i = 0; i < _candYs.Count; i++)
                if (MathF.Abs(_candYs[i] - y) < 3f) return;
            _candYs.Add(y);
        }

        AddY(obsMinY - ArchClearY);
        AddY(obsMinY - ArchClearY - LaneStep);
        AddY(obsMaxY + ArchClearY);
        AddY(obsMaxY + ArchClearY + LaneStep);

        if (_midCards.Count > 0)
        {
            float midMinY = float.MaxValue, midMaxY = float.MinValue;
            for (int i = 0; i < _midCards.Count; i++)
            {
                if (_midCards[i].Y < midMinY) midMinY = _midCards[i].Y;
                if (_midCards[i].Bottom > midMaxY) midMaxY = _midCards[i].Bottom;
            }
            AddY(midMinY - ArchClearY);
            AddY(midMaxY + ArchClearY);

            // Check horizontal corridors between stacked middle-column cards.
            _midCards.Sort((a, b) => a.Y.CompareTo(b.Y));
            float runningBottom = _midCards[0].Bottom;
            for (int i = 1; i < _midCards.Count; i++)
            {
                float gap = _midCards[i].Y - runningBottom;
                if (gap >= SmoothHardY * 2f + 4f)
                    AddY((runningBottom + _midCards[i].Y) * 0.5f);
                if (_midCards[i].Bottom > runningBottom) runningBottom = _midCards[i].Bottom;
            }
        }

        // Port-aligned smooth cruise levels (prevents unnecessary double-S wave when a port already clears the obstacle).
        if (w.Y0 <= obsMinY - SmoothHardY - 2f || w.Y0 >= obsMaxY + SmoothHardY + 2f)
            AddY(w.Y0);
        if (w.Y1 <= obsMinY - SmoothHardY - 2f || w.Y1 >= obsMaxY + SmoothHardY + 2f)
            AddY(w.Y1);

        // Expand nudged parallel lanes around already-occupied horizontal lanes.
        int baseYCount = _candYs.Count;
        for (int i = 0; i < baseYCount; i++)
        {
            float cy = _candYs[i];
            for (int u = 0; u < _usedHLanes.Count; u++)
            {
                var used = _usedHLanes[u];
                if (used.End < obsMinX - 24f || used.Start > obsMaxX + 24f) continue;
                if (MathF.Abs(cy - used.Coord) < LaneStep * 0.9f)
                {
                    AddY(used.Coord - LaneStep);
                    AddY(used.Coord + LaneStep);
                    AddY(used.Coord - LaneStep * 2f);
                    AddY(used.Coord + LaneStep * 2f);
                }
            }
        }

        // 3. Gather candidate corridor transition X coordinates (left & right of obstacle cluster).
        _candLeftXs.Clear();
        _candRightXs.Clear();
        void AddUnique(List<float> list, float x, float minX, float maxX)
        {
            if (x < minX || x > maxX) return;
            for (int i = 0; i < list.Count; i++)
                if (MathF.Abs(list[i] - x) < 4f) return;
            list.Add(x);
        }

        float leftRoom = obsMinX - w.X0;
        if (leftRoom >= 24f)
        {
            if (leftRoom >= 44f) AddUnique(_candLeftXs, obsMinX, w.X0 + 22f, w.X1 - 24f);
            AddUnique(_candLeftXs, obsMinX - MathF.Min(10f, leftRoom * 0.25f), w.X0 + 22f, w.X1 - 24f);
            AddUnique(_candLeftXs, obsMinX - MathF.Min(20f, leftRoom * 0.42f), w.X0 + 22f, w.X1 - 24f);
            for (int u = 0; u < _usedVLanes.Count; u++)
            {
                float ux = _usedVLanes[u].Coord;
                if (ux >= w.X0 && ux <= obsMinX + 8f)
                {
                    AddUnique(_candLeftXs, ux - LaneStep, w.X0 + 22f, obsMinX + 4f);
                    AddUnique(_candLeftXs, ux + LaneStep, w.X0 + 22f, obsMinX + 4f);
                }
            }
        }

        float rightRoom = w.X1 - obsMaxX;
        if (rightRoom >= 24f)
        {
            if (rightRoom >= 44f) AddUnique(_candRightXs, obsMaxX, w.X0 + 24f, w.X1 - 22f);
            AddUnique(_candRightXs, obsMaxX + MathF.Min(10f, rightRoom * 0.25f), w.X0 + 24f, w.X1 - 22f);
            AddUnique(_candRightXs, obsMaxX + MathF.Min(20f, rightRoom * 0.42f), w.X0 + 24f, w.X1 - 22f);
            for (int u = 0; u < _usedVLanes.Count; u++)
            {
                float ux = _usedVLanes[u].Coord;
                if (ux >= obsMaxX - 8f && ux <= w.X1)
                {
                    AddUnique(_candRightXs, ux - LaneStep, obsMaxX - 4f, w.X1 - 22f);
                    AddUnique(_candRightXs, ux + LaneStep, obsMaxX - 4f, w.X1 - 22f);
                }
            }
        }

        // 4. Score 2-segment (right-turn & left-turn) and 3-segment (bridge) smooth candidates.
        float bestScore = float.PositiveInfinity;
        UiCubicSegment[]? bestCurves = null;
        LaneSpan bestHLane = default;
        bool hasBestH = false;
        LaneSpan bestVLane1 = default, bestVLane2 = default;
        bool hasBestV1 = false, hasBestV2 = false;
        _bestSampleScratch.Clear();

        Span<UiCubicSegment> seg2 = stackalloc UiCubicSegment[2];
        Span<UiCubicSegment> seg3 = stackalloc UiCubicSegment[3];

        void EvaluateCandidate(
            ReadOnlySpan<UiCubicSegment> segs,
            float laneY,
            float hX0, float hX1,
            bool hasV1, float vX1, float vY1a, float vY1b,
            bool hasV2, float vX2, float vY2a, float vY2b)
        {
            if (!ValidateAndMeasureSmooth(segs, w, cards, srcIdx, dstIdx, out float arcLen, out float softPenalty))
                return;

            float score = arcLen + softPenalty + (segs.Length - 2) * 14f;

            // Penalize extreme steepness in narrow gaps.
            for (int i = 0; i < segs.Length; i++)
            {
                float sdx = MathF.Max(1f, segs[i].X1 - segs[i].X0);
                float sdy = MathF.Abs(segs[i].Y1 - segs[i].Y0);
                float slope = sdy / sdx;
                if (slope > 3.2f) score += (slope - 3.2f) * 28f;
            }

            // Prefer single clean sweep (port-aligned cruise + one corridor S-curve) over a two-stage vertical staircase.
            if (MathF.Abs(laneY - w.Y0) > 4f && MathF.Abs(laneY - w.Y1) > 4f
                && (laneY - w.Y0) * (w.Y1 - laneY) > 0f)
            {
                score += 55f;
            }

            // Mild tie-breaker favoring side closer to endpoints' vertical midpoint.
            score += MathF.Abs(laneY - (w.Y0 + w.Y1) * 0.5f) * 0.04f;

            // Penalize overlapping an already-reserved horizontal lane.
            if (hX1 > hX0 + 8f)
            {
                for (int u = 0; u < _usedHLanes.Count; u++)
                {
                    var used = _usedHLanes[u];
                    if (used.End <= hX0 + 4f || used.Start >= hX1 - 4f) continue;
                    float dy = MathF.Abs(laneY - used.Coord);
                    if (dy < LaneStep * 0.85f)
                        score += 220f * (1f - dy / (LaneStep * 0.85f));
                }
            }

            // Penalize overlapping vertical turn corridors.
            void CheckVOverlap(float vx, float ya, float yb)
            {
                float lo = MathF.Min(ya, yb), hi = MathF.Max(ya, yb);
                if (hi - lo < 16f) return;
                for (int u = 0; u < _usedVLanes.Count; u++)
                {
                    var used = _usedVLanes[u];
                    if (used.End <= lo + 6f || used.Start >= hi - 6f) continue;
                    float dx = MathF.Abs(vx - used.Coord);
                    if (dx < LaneStep * 0.85f)
                        score += 110f * (1f - dx / (LaneStep * 0.85f));
                }
            }
            if (hasV1) CheckVOverlap(vX1, vY1a, vY1b);
            if (hasV2) CheckVOverlap(vX2, vY2a, vY2b);

            if (score >= bestScore) return;

            // Count crossings against already-placed wires.
            int crossings = CountCrossings(_sampleScratch, w);
            score += crossings * 32f;
            if (score >= bestScore) return;

            bestScore = score;
            bestCurves = segs.ToArray();
            hasBestH = hX1 > hX0 + 8f;
            bestHLane = new LaneSpan(hX0, hX1, laneY);
            hasBestV1 = hasV1 && MathF.Abs(vY1b - vY1a) >= 16f;
            bestVLane1 = new LaneSpan(MathF.Min(vY1a, vY1b), MathF.Max(vY1a, vY1b), vX1);
            hasBestV2 = hasV2 && MathF.Abs(vY2b - vY2a) >= 16f;
            bestVLane2 = new LaneSpan(MathF.Min(vY2a, vY2b), MathF.Max(vY2a, vY2b), vX2);
            _bestSampleScratch.Clear();
            _bestSampleScratch.AddRange(_sampleScratch);
        }

        for (int yi = 0; yi < _candYs.Count; yi++)
        {
            float laneY = _candYs[yi];

            // Topology A: 2-segment right-turn (P0 -> (bx, laneY) -> P1)
            for (int r = 0; r < _candRightXs.Count; r++)
            {
                float bx = _candRightXs[r];
                seg2[0] = MakeHorizontalCubic(w.X0, w.Y0, bx, laneY);
                seg2[1] = MakeHorizontalCubic(bx, laneY, w.X1, w.Y1);
                float turnMidX = (bx + w.X1) * 0.5f;
                EvaluateCandidate(seg2, laneY, w.X0, bx, true, turnMidX, laneY, w.Y1, false, 0, 0, 0);
            }

            // Topology B: 2-segment left-turn (P0 -> (ax, laneY) -> P1)
            for (int l = 0; l < _candLeftXs.Count; l++)
            {
                float ax = _candLeftXs[l];
                seg2[0] = MakeHorizontalCubic(w.X0, w.Y0, ax, laneY);
                seg2[1] = MakeHorizontalCubic(ax, laneY, w.X1, w.Y1);
                float turnMidX = (w.X0 + ax) * 0.5f;
                EvaluateCandidate(seg2, laneY, ax, w.X1, true, turnMidX, w.Y0, laneY, false, 0, 0, 0);
            }

            // Topology C: 3-segment smooth arch (P0 -> (ax, laneY) -> (bx, laneY) -> P1)
            int maxL = Math.Min(_candLeftXs.Count, 3);
            int maxR = Math.Min(_candRightXs.Count, 3);
            for (int l = 0; l < maxL; l++)
            {
                float ax = _candLeftXs[l];
                for (int r = 0; r < maxR; r++)
                {
                    float bx = _candRightXs[r];
                    if (bx <= ax + 16f) continue;
                    seg3[0] = MakeHorizontalCubic(w.X0, w.Y0, ax, laneY);
                    seg3[1] = MakeHorizontalCubic(ax, laneY, bx, laneY);
                    seg3[2] = MakeHorizontalCubic(bx, laneY, w.X1, w.Y1);
                    EvaluateCandidate(
                        seg3, laneY, ax, bx,
                        true, (w.X0 + ax) * 0.5f, w.Y0, laneY,
                        true, (bx + w.X1) * 0.5f, laneY, w.Y1);
                }
            }
        }

        if (bestCurves == null) return null;

        if (hasBestH) _usedHLanes.Add(bestHLane);
        if (hasBestV1) _usedVLanes.Add(bestVLane1);
        if (hasBestV2) _usedVLanes.Add(bestVLane2);

        ComputeCurvesChevron(bestCurves, w.Kind == CanvasWireKind.MicrophoneInput, wireIdx,
            out float prevX, out float prevY, out float tipX, out float tipY, out bool hasChevron);
        RecordPlacedPolyline(wireIdx, w, _bestSampleScratch);

        return new CanvasWireRoute
        {
            Curves = bestCurves,
            ChevronPrevX = prevX,
            ChevronPrevY = prevY,
            ChevronTipX = tipX,
            ChevronTipY = tipY,
            HasChevron = hasChevron,
        };
    }

    private bool ValidateAndMeasureSmooth(
        ReadOnlySpan<UiCubicSegment> segs,
        CanvasWire w,
        IReadOnlyList<UiRect> cards,
        int srcIdx,
        int dstIdx,
        out float arcLength,
        out float softPenalty)
    {
        arcLength = 0f;
        softPenalty = 0f;
        _sampleScratch.Clear();
        _sampleScratch.Add(new UiPoint(segs[0].X0, segs[0].Y0));

        float lastPolyX = segs[0].X0, lastPolyY = segs[0].Y0;
        for (int k = 0; k < segs.Length; k++)
        {
            var s = segs[k];
            float chord = MathF.Sqrt((s.X1 - s.X0) * (s.X1 - s.X0) + (s.Y1 - s.Y0) * (s.Y1 - s.Y0));
            int steps = Math.Clamp((int)(chord / 10f), 10, 44);
            float prevX = s.X0, prevY = s.Y0;

            for (int step = 1; step <= steps; step++)
            {
                float t = step / (float)steps;
                CanvasWireGeometryCache.EvaluateCubic(s.X0, s.Y0, s.Cx1, s.Cy1, s.Cx2, s.Cy2, s.X1, s.Y1, t, out float x, out float y);
                float dx = x - prevX, dy = y - prevY;
                arcLength += MathF.Sqrt(dx * dx + dy * dy);
                prevX = x; prevY = y;

                bool isTerminalEndpoint = (k == segs.Length - 1 && step == steps);
                if (!isTerminalEndpoint)
                {
                    for (int i = 0; i < cards.Count; i++)
                    {
                        var c = cards[i];
                        bool isSrc = i == srcIdx;
                        bool isDst = i == dstIdx;
                        if (PointHitsCard(c, isSrc, isDst, w, x, y, SmoothHardLeft, SmoothHardRight, SmoothHardY))
                            return false;

                        if (!isSrc && !isDst
                            && x > c.X - SmoothPrefLeft && x < c.Right + SmoothPrefRight
                            && y > c.Y - SmoothPrefY && y < c.Bottom + SmoothPrefY)
                        {
                            float penX = MathF.Min(x - (c.X - SmoothPrefLeft), (c.Right + SmoothPrefRight) - x);
                            float penY = MathF.Min(y - (c.Y - SmoothPrefY), (c.Bottom + SmoothPrefY) - y);
                            softPenalty += MathF.Min(penX, penY) * 1.4f;
                        }
                    }
                }

                float pdx = x - lastPolyX, pdy = y - lastPolyY;
                if (isTerminalEndpoint || pdx * pdx + pdy * pdy >= 400f)
                {
                    _sampleScratch.Add(new UiPoint(x, y));
                    lastPolyX = x; lastPolyY = y;
                }
            }
        }
        return true;
    }

    private CanvasWireRoute? TryRouteOrthogonalAStar(int wireIdx, CanvasWire w, IReadOnlyList<UiRect> cards, int srcIdx, int dstIdx)
    {
        // Adaptive safe port stubs so tight card placement doesn't immediately invalidate start/end.
        float stubStart = ComputeSafeStub(w.X0, w.Y0, +1f, 15f, cards, srcIdx, dstIdx);
        float stubEnd = ComputeSafeStub(w.X1, w.Y1, -1f, 15f, cards, srcIdx, dstIdx);
        float startX = w.X0 + stubStart;
        float endX = w.X1 - stubEnd;

        float srcHardR = MathF.Min(AStarHardRight, MathF.Max(2f, stubStart - 1.5f));
        float dstHardL = MathF.Min(AStarHardLeft, MathF.Max(2f, stubEnd - 1.5f));

        // Build deduplicated Hanan + corridor-midline grid.
        _gridXs.Clear();
        _gridYs.Clear();
        _gridXs.Add(startX);
        _gridXs.Add(endX);
        _gridYs.Add(w.Y0);
        _gridYs.Add(w.Y1);

        float minCardX = MathF.Min(startX, endX), maxCardX = MathF.Max(startX, endX);
        float minCardY = MathF.Min(w.Y0, w.Y1), maxCardY = MathF.Max(w.Y0, w.Y1);
        for (int i = 0; i < cards.Count; i++)
        {
            var c = cards[i];
            _gridXs.Add(c.X - 15f);
            _gridXs.Add(c.Right + 17f);
            _gridYs.Add(c.Y - 13f);
            _gridYs.Add(c.Bottom + 13f);
            if (c.X < minCardX) minCardX = c.X;
            if (c.Right > maxCardX) maxCardX = c.Right;
            if (c.Y < minCardY) minCardY = c.Y;
            if (c.Bottom > maxCardY) maxCardY = c.Bottom;
        }
        // Spacious outer wrap rails around the entire cluster.
        _gridXs.Add(minCardX - 24f);
        _gridXs.Add(maxCardX + 24f);
        _gridYs.Add(minCardY - 24f);
        _gridYs.Add(maxCardY + 24f);

        // Add horizontal & vertical corridor midlines between cards.
        for (int i = 0; i < cards.Count; i++)
        {
            var a = cards[i];
            for (int j = 0; j < cards.Count; j++)
            {
                if (i == j) continue;
                var b = cards[j];
                float gapX = b.X - a.Right;
                if (gapX >= 14f && gapX <= 160f)
                    _gridXs.Add((a.Right + b.X) * 0.5f);
                float gapY = b.Y - a.Bottom;
                if (gapY >= 12f && gapY <= 160f)
                    _gridYs.Add((a.Bottom + b.Y) * 0.5f);
            }
        }

        // Add nudged lane offsets around already-used lanes.
        for (int u = 0; u < _usedHLanes.Count; u++)
        {
            _gridYs.Add(_usedHLanes[u].Coord - LaneStep);
            _gridYs.Add(_usedHLanes[u].Coord + LaneStep);
        }
        for (int u = 0; u < _usedVLanes.Count; u++)
        {
            _gridXs.Add(_usedVLanes[u].Coord - LaneStep);
            _gridXs.Add(_usedVLanes[u].Coord + LaneStep);
        }

        var xx = DeduplicateSorted(_gridXs, startX, endX);
        var yy = DeduplicateSorted(_gridYs, w.Y0, w.Y1);
        int startXi = FindNearestIndex(xx, startX);
        int endXi = FindNearestIndex(xx, endX);
        int startYi = FindNearestIndex(yy, w.Y0);
        int endYi = FindNearestIndex(yy, w.Y1);

        _astarQueue.Clear();
        _astarCost.Clear();
        _astarPrev.Clear();

        var first = (X: startXi, Y: startYi, Dir: DirRight);
        _astarCost[first] = 0f;
        _astarQueue.Enqueue((first.X, first.Y, first.Dir, 0f), MathF.Abs(endX - xx[startXi]) + MathF.Abs(w.Y1 - yy[startYi]));

        bool found = false;
        (int X, int Y, byte Dir) goal = default;

        while (_astarQueue.TryDequeue(out var item, out _))
        {
            var p = (item.X, item.Y, item.Dir);
            if (_astarCost.TryGetValue(p, out float bestG) && item.G > bestG + 0.01f)
                continue;

            // Goal MUST arrive facing DirRight so turning vertically into the target port pays fair bend cost & never hairpins.
            if (p.X == endXi && p.Y == endYi && p.Dir == DirRight)
            {
                found = true;
                goal = p;
                break;
            }

            float x = xx[p.X], y = yy[p.Y];

            // If at (endXi, endYi) arriving Up/Down, allow final turn into DirRight (paying TurnPenalty fairly!).
            if (p.X == endXi && p.Y == endYi && (p.Dir == DirUp || p.Dir == DirDown))
            {
                var finishState = (endXi, endYi, DirRight);
                float ng = bestG + TurnPenalty;
                if (!_astarCost.TryGetValue(finishState, out float oldG) || ng < oldG)
                {
                    _astarCost[finishState] = ng;
                    _astarPrev[finishState] = p;
                    _astarQueue.Enqueue((endXi, endYi, DirRight, ng), ng);
                }
            }

            // 4-direction expansion (180° U-turns strictly forbidden).
            if (p.Dir != DirLeft) Visit(p.X + 1, p.Y, DirRight);
            if (p.Dir != DirRight) Visit(p.X - 1, p.Y, DirLeft);
            if (p.Dir != DirDown) Visit(p.X, p.Y - 1, DirUp);
            if (p.Dir != DirUp) Visit(p.X, p.Y + 1, DirDown);

            void Visit(int ni, int nj, byte nextDir)
            {
                if ((uint)ni >= (uint)xx.Length || (uint)nj >= (uint)yy.Length) return;
                float u = xx[ni], v = yy[nj];

                // Reject segments that clip any card's hard port-aware bounding box.
                float segMinX = MathF.Min(x, u), segMaxX = MathF.Max(x, u);
                float segMinY = MathF.Min(y, v), segMaxY = MathF.Max(y, v);
                float edgePenalty = 0f;
                for (int cIdx = 0; cIdx < cards.Count; cIdx++)
                {
                    var c = cards[cIdx];
                    float hl = cIdx == dstIdx ? dstHardL : AStarHardLeft;
                    float hr = cIdx == srcIdx ? srcHardR : AStarHardRight;
                    if (segMinX < c.Right + hr && segMaxX > c.X - hl &&
                        segMinY < c.Bottom + AStarHardY && segMaxY > c.Y - AStarHardY)
                        return;

                    if (segMinX < c.Right + AStarSoftRight && segMaxX > c.X - AStarSoftLeft &&
                        segMinY < c.Bottom + AStarSoftY && segMaxY > c.Y - AStarSoftY)
                        edgePenalty += 18f;
                }

                float segLen = MathF.Abs(x - u) + MathF.Abs(y - v);
                float turn = nextDir == p.Dir ? 0f : TurnPenalty;

                // Soft penalty for overlapping an already-occupied parallel lane.
                float lanePen = 0f;
                bool horiz = nextDir is DirRight or DirLeft;
                if (horiz)
                {
                    for (int idx = 0; idx < _usedHLanes.Count; idx++)
                    {
                        var sp = _usedHLanes[idx];
                        if (sp.End > segMinX + 2f && sp.Start < segMaxX - 2f && MathF.Abs(y - sp.Coord) < 7f)
                        { lanePen += 140f; break; }
                    }
                }
                else
                {
                    for (int idx = 0; idx < _usedVLanes.Count; idx++)
                    {
                        var sp = _usedVLanes[idx];
                        if (sp.End > segMinY + 2f && sp.Start < segMaxY - 2f && MathF.Abs(x - sp.Coord) < 7f)
                        { lanePen += 140f; break; }
                    }
                }

                float crossPen = CountSegmentCrossings(x, y, u, v, w) * 22f;
                float g = bestG + segLen + turn + edgePenalty + lanePen + crossPen;

                var next = (ni, nj, nextDir);
                if (_astarCost.TryGetValue(next, out float prevBest) && prevBest <= g) return;
                _astarCost[next] = g;
                _astarPrev[next] = p;

                // Admissible heuristic: Manhattan distance + at least 1 turn if not aligned horizontally left of goal.
                float h = MathF.Abs(endX - u) + MathF.Abs(w.Y1 - v);
                if (nextDir != DirRight || u > endX + 0.5f || MathF.Abs(v - w.Y1) > 0.5f)
                    h += TurnPenalty * 0.5f;
                _astarQueue.Enqueue((ni, nj, nextDir, g), g + h);
            }
        }

        if (!found) return null;

        // Reconstruct and simplify collinear points.
        _sampleScratch.Clear();
        _sampleScratch.Add(new UiPoint(w.X1, w.Y1));
        var cur = goal;
        while (cur != first)
        {
            var pt = new UiPoint(xx[cur.X], yy[cur.Y]);
            if (_sampleScratch.Count == 0 || DistSq(_sampleScratch[^1], pt) > 0.25f)
                _sampleScratch.Add(pt);
            cur = _astarPrev[cur];
        }
        var startPt = new UiPoint(xx[first.X], yy[first.Y]);
        if (_sampleScratch.Count == 0 || DistSq(_sampleScratch[^1], startPt) > 0.25f)
            _sampleScratch.Add(startPt);
        var originPt = new UiPoint(w.X0, w.Y0);
        if (DistSq(_sampleScratch[^1], originPt) > 0.25f)
            _sampleScratch.Add(originPt);
        _sampleScratch.Reverse();

        // Remove redundant collinear intermediate points.
        var poly = new List<UiPoint>(_sampleScratch.Count);
        for (int i = 0; i < _sampleScratch.Count; i++)
        {
            var pt = _sampleScratch[i];
            if (poly.Count >= 2)
            {
                var a = poly[^2];
                var b = poly[^1];
                bool colX = MathF.Abs(a.X - b.X) < 0.25f && MathF.Abs(b.X - pt.X) < 0.25f;
                bool colY = MathF.Abs(a.Y - b.Y) < 0.25f && MathF.Abs(b.Y - pt.Y) < 0.25f;
                if (colX || colY) { poly[^1] = pt; continue; }
            }
            poly.Add(pt);
        }

        var routeArr = poly.ToArray();

        // Register long segments into used lanes for subsequent wires.
        for (int i = 1; i < routeArr.Length; i++)
        {
            var a = routeArr[i - 1];
            var b = routeArr[i];
            if (MathF.Abs(a.Y - b.Y) < 0.5f && MathF.Abs(b.X - a.X) >= 24f)
                _usedHLanes.Add(new LaneSpan(MathF.Min(a.X, b.X), MathF.Max(a.X, b.X), a.Y));
            else if (MathF.Abs(a.X - b.X) < 0.5f && MathF.Abs(b.Y - a.Y) >= 24f)
                _usedVLanes.Add(new LaneSpan(MathF.Min(a.Y, b.Y), MathF.Max(a.Y, b.Y), a.X));
        }

        ComputePolylineChevron(routeArr, CornerRadiusDefault, w.Kind == CanvasWireKind.MicrophoneInput, wireIdx,
            out float prevX, out float prevY, out float tipX, out float tipY, out bool hasChevron);
        RecordPlacedPolyline(wireIdx, w, poly);

        return new CanvasWireRoute
        {
            Polyline = routeArr,
            CornerRadius = CornerRadiusDefault,
            ChevronPrevX = prevX,
            ChevronPrevY = prevY,
            ChevronTipX = tipX,
            ChevronTipY = tipY,
            HasChevron = hasChevron,
        };
    }

    private static float ComputeSafeStub(float px, float py, float dirX, float desired, IReadOnlyList<UiRect> cards, int srcIdx, int dstIdx)
    {
        float stub = desired;
        for (int i = 0; i < cards.Count; i++)
        {
            if (i == srcIdx || i == dstIdx) continue;
            var c = cards[i];
            if (py < c.Y - AStarHardY || py > c.Bottom + AStarHardY) continue;
            if (dirX > 0f && c.X > px - 1f)
            {
                float avail = (c.X - AStarHardLeft) - px;
                if (avail > 4f) stub = MathF.Min(stub, avail * 0.5f);
            }
            else if (dirX < 0f && c.Right < px + 1f)
            {
                float avail = px - (c.Right + AStarHardRight);
                if (avail > 4f) stub = MathF.Min(stub, avail * 0.5f);
            }
        }
        return Math.Clamp(stub, 6f, desired);
    }

    private static float[] DeduplicateSorted(List<float> values, float pinnedA, float pinnedB)
    {
        values.Sort();
        var merged = new List<float>(values.Count);
        for (int i = 0; i < values.Count; i++)
        {
            float v = values[i];
            if (merged.Count == 0) { merged.Add(v); continue; }
            float prev = merged[^1];
            bool vPinned = MathF.Abs(v - pinnedA) < 0.01f || MathF.Abs(v - pinnedB) < 0.01f;
            bool prevPinned = MathF.Abs(prev - pinnedA) < 0.01f || MathF.Abs(prev - pinnedB) < 0.01f;
            float threshold = vPinned && prevPinned ? 0.5f : 2.5f;
            if (v - prev < threshold)
            {
                // Preserve exact pinned port/stub coordinates over nearby generated grid rails.
                if (vPinned && !prevPinned)
                    merged[^1] = v;
                continue;
            }
            merged.Add(v);
        }
        return merged.ToArray();
    }

    private static int FindNearestIndex(float[] sorted, float target)
    {
        int best = 0;
        float bestDist = MathF.Abs(sorted[0] - target);
        for (int i = 1; i < sorted.Length; i++)
        {
            float d = MathF.Abs(sorted[i] - target);
            if (d < bestDist) { bestDist = d; best = i; }
        }
        return best;
    }

    private void RecordDirectWire(int wireIdx, CanvasWire w, float cx1, float cy1, float cx2, float cy2)
    {
        int offset = _placedSegs.Count;
        float px = w.X0, py = w.Y0;
        const int steps = 12;
        for (int s = 1; s <= steps; s++)
        {
            CanvasWireGeometryCache.EvaluateCubic(w.X0, w.Y0, cx1, cy1, cx2, cy2, w.X1, w.Y1, s / (float)steps, out float x, out float y);
            _placedSegs.Add(new PolySegment(px, py, x, y));
            px = x; py = y;
        }
        _placedWires.Add(new PlacedWire(wireIdx, w.X0, w.Y0, w.X1, w.Y1, offset, _placedSegs.Count - offset));
    }

    private void RecordPlacedPolyline(int wireIdx, CanvasWire w, IReadOnlyList<UiPoint> pts)
    {
        int offset = _placedSegs.Count;
        for (int i = 1; i < pts.Count; i++)
            _placedSegs.Add(new PolySegment(pts[i - 1].X, pts[i - 1].Y, pts[i].X, pts[i].Y));
        _placedWires.Add(new PlacedWire(wireIdx, w.X0, w.Y0, w.X1, w.Y1, offset, _placedSegs.Count - offset));
    }

    private int CountCrossings(IReadOnlyList<UiPoint> poly, CanvasWire w)
    {
        int total = 0;
        for (int i = 1; i < poly.Count; i++)
            total += CountSegmentCrossings(poly[i - 1].X, poly[i - 1].Y, poly[i].X, poly[i].Y, w);
        return total;
    }

    private int CountSegmentCrossings(float ax, float ay, float bx, float by, CanvasWire w)
    {
        int count = 0;
        float minX = MathF.Min(ax, bx), maxX = MathF.Max(ax, bx);
        float minY = MathF.Min(ay, by), maxY = MathF.Max(ay, by);
        for (int p = 0; p < _placedWires.Count; p++)
        {
            var pw = _placedWires[p];
            int end = pw.Offset + pw.Count;
            for (int i = pw.Offset; i < end; i++)
            {
                var s = _placedSegs[i];
                if (MathF.Max(s.Ax, s.Bx) < minX || MathF.Min(s.Ax, s.Bx) > maxX ||
                    MathF.Max(s.Ay, s.By) < minY || MathF.Min(s.Ay, s.By) > maxY)
                    continue;
                if (!SegmentsIntersect(ax, ay, bx, by, s.Ax, s.Ay, s.Bx, s.By, out float ix, out float iy))
                    continue;
                // Ignore shared port convergence within 14px of either endpoint.
                if (DistSq(ix, iy, w.X0, w.Y0) < 196f || DistSq(ix, iy, w.X1, w.Y1) < 196f)
                    continue;
                count++;
                break; // Count at most once per wire per segment.
            }
        }
        return count;
    }

    private static bool SegmentsIntersect(
        float ax, float ay, float bx, float by,
        float cx, float cy, float dx, float dy,
        out float ix, out float iy)
    {
        ix = iy = 0f;
        float rX = bx - ax, rY = by - ay;
        float sX = dx - cx, sY = dy - cy;
        float denom = rX * sY - rY * sX;
        if (MathF.Abs(denom) < 0.0001f) return false;
        float qpX = cx - ax, qpY = cy - ay;
        float t = (qpX * sY - qpY * sX) / denom;
        float u = (qpX * rY - qpY * rX) / denom;
        if (t <= 0.02f || t >= 0.98f || u <= 0.02f || u >= 0.98f) return false;
        ix = ax + t * rX;
        iy = ay + t * rY;
        return true;
    }

    private float MinDistanceSqToOtherWires(float px, float py, int selfWireIdx)
    {
        float best = float.MaxValue;
        for (int p = 0; p < _placedWires.Count; p++)
        {
            var pw = _placedWires[p];
            if (pw.WireIndex == selfWireIdx) continue;
            int end = pw.Offset + pw.Count;
            for (int i = pw.Offset; i < end; i++)
            {
                var s = _placedSegs[i];
                float d2 = CanvasWireGeometryCache.PointToSegmentDistanceSq(px, py, s.Ax, s.Ay, s.Bx, s.By);
                if (d2 < best) best = d2;
            }
        }
        return best;
    }

    private void ComputeCurvesChevron(
        UiCubicSegment[] curves, bool reverseToLeft, int wireIdx,
        out float prevX, out float prevY, out float tipX, out float tipY, out bool hasChevron)
    {
        int bestSeg = 0;
        float maxLen = -1f;
        for (int i = 0; i < curves.Length; i++)
        {
            var c = curves[i];
            float len = MathF.Sqrt((c.X1 - c.X0) * (c.X1 - c.X0) + (c.Y1 - c.Y0) * (c.Y1 - c.Y0));
            if (len > maxLen) { maxLen = len; bestSeg = i; }
        }
        var s = curves[bestSeg];
        ReadOnlySpan<float> candidates = reverseToLeft
            ? [0.46f, 0.34f, 0.58f, 0.26f, 0.70f]
            : [0.54f, 0.66f, 0.42f, 0.74f, 0.30f];

        float chosenT = candidates[0];
        float bestClearSq = -1f;
        for (int i = 0; i < candidates.Length; i++)
        {
            float t = candidates[i];
            CanvasWireGeometryCache.EvaluateCubic(s.X0, s.Y0, s.Cx1, s.Cy1, s.Cx2, s.Cy2, s.X1, s.Y1, t, out float cx, out float cy);
            float clearSq = MinDistanceSqToOtherWires(cx, cy, wireIdx);
            if (clearSq >= 256f) { chosenT = t; break; } // >= 16px clear of other wires
            if (clearSq > bestClearSq) { bestClearSq = clearSq; chosenT = t; }
        }

        float dt = reverseToLeft ? -0.025f : 0.025f;
        CanvasWireGeometryCache.EvaluateCubic(s.X0, s.Y0, s.Cx1, s.Cy1, s.Cx2, s.Cy2, s.X1, s.Y1, chosenT, out tipX, out tipY);
        CanvasWireGeometryCache.EvaluateCubic(s.X0, s.Y0, s.Cx1, s.Cy1, s.Cx2, s.Cy2, s.X1, s.Y1, Math.Clamp(chosenT - dt, 0f, 1f), out prevX, out prevY);
        hasChevron = DistSq(prevX, prevY, tipX, tipY) > 0.0001f;
    }

    private void ComputePolylineChevron(
        UiPoint[] route, float cornerRadius, bool reverseToLeft, int wireIdx,
        out float prevX, out float prevY, out float tipX, out float tipY, out bool hasChevron)
    {
        prevX = prevY = tipX = tipY = 0f;
        hasChevron = false;
        if (route.Length < 2) return;

        int longest = 1;
        float maxLen = -1f;
        for (int j = 1; j < route.Length; j++)
        {
            float len = MathF.Sqrt(DistSq(route[j - 1], route[j]));
            if (len > maxLen) { maxLen = len; longest = j; }
        }
        var a = route[longest - 1];
        var b = route[longest];
        if (reverseToLeft) (a, b) = (b, a);
        float segLen = MathF.Sqrt(DistSq(a, b));
        if (segLen < 1f) return;

        // Keep chevron clear of rounded corners at segment ends.
        float margin = MathF.Min(cornerRadius + 6f, segLen * 0.35f);
        float tMin = margin / segLen;
        float tMax = 1f - tMin;
        ReadOnlySpan<float> candidates = [0.50f, 0.64f, 0.36f, 0.76f, 0.24f];

        float chosenT = 0.50f;
        float bestClearSq = -1f;
        for (int i = 0; i < candidates.Length; i++)
        {
            float t = Math.Clamp(candidates[i], tMin, tMax);
            float cx = a.X + (b.X - a.X) * t;
            float cy = a.Y + (b.Y - a.Y) * t;
            float clearSq = MinDistanceSqToOtherWires(cx, cy, wireIdx);
            if (clearSq >= 256f) { chosenT = t; break; }
            if (clearSq > bestClearSq) { bestClearSq = clearSq; chosenT = t; }
        }

        tipX = a.X + (b.X - a.X) * chosenT;
        tipY = a.Y + (b.Y - a.Y) * chosenT;
        float backStep = MathF.Min(6f, segLen * 0.25f) / segLen;
        prevX = a.X + (b.X - a.X) * MathF.Max(0f, chosenT - backStep);
        prevY = a.Y + (b.Y - a.Y) * MathF.Max(0f, chosenT - backStep);
        hasChevron = true;
    }

    private static float DistSq(UiPoint a, UiPoint b) => DistSq(a.X, a.Y, b.X, b.Y);
    private static float DistSq(float ax, float ay, float bx, float by)
    {
        float dx = bx - ax, dy = by - ay;
        return dx * dx + dy * dy;
    }
}

/// <summary>
/// Manages cached ID2D1PathGeometry instances for active routing wires.
/// Batch-routes obstructed wires together so parallel lanes stay separated and smooth curves remain unified;
/// unchanged frames reuse cached geometries with zero routing work.
/// </summary>
internal sealed class CanvasWireGeometryCache : IDisposable
{
    private struct Entry
    {
        public float X0, Y0, X1, Y1;
        public CanvasWireKind Kind;
        public nint Geometry;
        public int Stamp, Layout;
        public CanvasWireRoute? Route;
        public bool WasRouted;
    }

    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly List<UiRect> _cards = [];
    private readonly CanvasWireRouter _router = new();
    private int _stamp;
    private int _layout;
    private int _lastWireCount = -1;

    public void UpdateFrame(List<UiRect> cards, List<CanvasWire> wires, Span<nint> geometries)
    {
        _stamp++;
        bool cardsChanged = cards.Count != _cards.Count;
        if (!cardsChanged)
        {
            for (int i = 0; i < cards.Count; i++)
                if (cards[i] != _cards[i]) { cardsChanged = true; break; }
        }
        if (cardsChanged)
        {
            _cards.Clear();
            _cards.AddRange(cards);
            _layout++;
        }

        // Fast path: if cards and every wire endpoint match the previous frame, reuse all cached geometries untouched.
        bool anyDirty = cardsChanged || wires.Count != _lastWireCount;
        if (!anyDirty)
        {
            for (int i = 0; i < wires.Count; i++)
            {
                var w = wires[i];
                if (!_entries.TryGetValue(w.Key, out var e)
                    || e.Geometry == 0
                    || e.Layout != _layout
                    || e.Kind != w.Kind
                    || MathF.Abs(e.X0 - w.X0) >= 0.25f || MathF.Abs(e.Y0 - w.Y0) >= 0.25f
                    || MathF.Abs(e.X1 - w.X1) >= 0.25f || MathF.Abs(e.Y1 - w.Y1) >= 0.25f)
                {
                    anyDirty = true;
                    break;
                }
            }
        }

        if (!anyDirty)
        {
            for (int i = 0; i < wires.Count; i++)
            {
                var w = wires[i];
                var e = _entries[w.Key];
                w.Route = e.Route;
                wires[i] = w;
                e.Stamp = _stamp;
                _entries[w.Key] = e;
                geometries[i] = e.Geometry;
            }
            EndFramePrune();
            return;
        }

        // Batch route all wires together so parallel bypass lanes and crossings are coordinated.
        int n = wires.Count;
        Span<bool> wasRouted = n <= 64 ? stackalloc bool[n] : new bool[n];
        for (int i = 0; i < n; i++)
            if (_entries.TryGetValue(wires[i].Key, out var prev))
                wasRouted[i] = prev.WasRouted;

        var routes = new CanvasWireRoute?[n];
        _router.RouteBatch(_cards, wires, wasRouted, routes);

        for (int i = 0; i < n; i++)
        {
            var w = wires[i];
            var route = routes[i];
            if (_entries.TryGetValue(w.Key, out var existing) && existing.Geometry != 0)
            {
                nint old = existing.Geometry;
                D2dSharedContext.ReleaseGeometry(ref old);
            }

            ComputeControlPoints(w.X0, w.Y0, w.X1, w.Y1, out float cx1, out float cy1, out float cx2, out float cy2);
            nint geom = D2dSharedContext.Instance.CreateCubicBezierGeometry(
                w.X0, w.Y0, cx1, cy1, cx2, cy2, w.X1, w.Y1,
                route: route?.Polyline ?? default,
                curves: route?.Curves ?? default,
                cornerRadius: route?.CornerRadius ?? 16f);

            w.Route = route;
            wires[i] = w;
            geometries[i] = geom;
            _entries[w.Key] = new Entry
            {
                X0 = w.X0, Y0 = w.Y0, X1 = w.X1, Y1 = w.Y1,
                Kind = w.Kind,
                Geometry = geom,
                Stamp = _stamp,
                Layout = _layout,
                Route = route,
                WasRouted = route?.IsRouted == true,
            };
        }

        _lastWireCount = n;
        EndFramePrune();
    }

    public void EndFramePrune()
    {
        List<string>? stale = null;
        foreach (var pair in _entries)
        {
            if (pair.Value.Stamp != _stamp)
                (stale ??= new()).Add(pair.Key);
        }
        if (stale == null) return;
        foreach (var key in stale)
        {
            if (_entries.Remove(key, out var e) && e.Geometry != 0)
            {
                nint g = e.Geometry;
                D2dSharedContext.ReleaseGeometry(ref g);
            }
        }
    }

    public void Clear()
    {
        foreach (var e in _entries.Values)
        {
            nint g = e.Geometry;
            D2dSharedContext.ReleaseGeometry(ref g);
        }
        _entries.Clear();
        _lastWireCount = -1;
    }

    public void Dispose() => Clear();

    public static void ComputeControlPoints(float x0, float y0, float x1, float y1,
        out float cx1, out float cy1, out float cx2, out float cy2)
    {
        float dx = x1 - x0;
        float handle = dx >= 0f
            ? Math.Clamp(dx * 0.48f, 48f, 180f)
            : Math.Clamp(MathF.Abs(dx) * 0.35f + 64f, 64f, 190f);
        cx1 = x0 + handle;
        cy1 = y0;
        cx2 = x1 - handle;
        cy2 = y1;
    }

    internal static float PointToSegmentDistanceSq(float x, float y, float ax, float ay, float bx, float by)
    {
        float dx = bx - ax, dy = by - ay;
        float t = Math.Clamp(((x - ax) * dx + (y - ay) * dy) / Math.Max(dx * dx + dy * dy, 0.0001f), 0f, 1f);
        float rx = x - ax - t * dx, ry = y - ay - t * dy;
        return rx * rx + ry * ry;
    }

    public static float DistanceSquaredToWire(CanvasWire wire, float wx, float wy)
    {
        float minDistSq = float.MaxValue;
        if (wire.Route is { Curves: { Length: > 0 } curves })
        {
            const int steps = 16;
            for (int k = 0; k < curves.Length; k++)
            {
                var s = curves[k];
                float ax = s.X0, ay = s.Y0;
                for (int i = 1; i <= steps; i++)
                {
                    EvaluateCubic(s.X0, s.Y0, s.Cx1, s.Cy1, s.Cx2, s.Cy2, s.X1, s.Y1, i / (float)steps, out float px, out float py);
                    minDistSq = MathF.Min(minDistSq, PointToSegmentDistanceSq(wx, wy, ax, ay, px, py));
                    ax = px; ay = py;
                }
            }
            return minDistSq;
        }
        if (wire.Route is { Polyline: { Length: >= 2 } route } rInfo)
        {
            const float kappa = 0.56f;
            float maxR = MathF.Max(2f, rInfo.CornerRadius);
            float curX = route[0].X, curY = route[0].Y;
            for (int i = 1; i < route.Length - 1; i++)
            {
                var prev = route[i - 1];
                var corner = route[i];
                var next = route[i + 1];
                float dpx = prev.X - corner.X, dpy = prev.Y - corner.Y;
                float dnx = next.X - corner.X, dny = next.Y - corner.Y;
                float lenPrev = MathF.Sqrt(dpx * dpx + dpy * dpy);
                float lenNext = MathF.Sqrt(dnx * dnx + dny * dny);
                float r = MathF.Min(maxR, MathF.Min(lenPrev, lenNext) * 0.46f);
                if (r < 0.75f || lenPrev < 0.001f || lenNext < 0.001f)
                {
                    minDistSq = MathF.Min(minDistSq, PointToSegmentDistanceSq(wx, wy, curX, curY, corner.X, corner.Y));
                    curX = corner.X; curY = corner.Y;
                    continue;
                }
                float inX = corner.X + dpx * (r / lenPrev);
                float inY = corner.Y + dpy * (r / lenPrev);
                float outX = corner.X + dnx * (r / lenNext);
                float outY = corner.Y + dny * (r / lenNext);
                minDistSq = MathF.Min(minDistSq, PointToSegmentDistanceSq(wx, wy, curX, curY, inX, inY));
                float cp1x = inX + (corner.X - inX) * kappa, cp1y = inY + (corner.Y - inY) * kappa;
                float cp2x = outX + (corner.X - outX) * kappa, cp2y = outY + (corner.Y - outY) * kappa;
                float bx = inX, by = inY;
                for (int s = 1; s <= 4; s++)
                {
                    EvaluateCubic(inX, inY, cp1x, cp1y, cp2x, cp2y, outX, outY, s * 0.25f, out float qx, out float qy);
                    minDistSq = MathF.Min(minDistSq, PointToSegmentDistanceSq(wx, wy, bx, by, qx, qy));
                    bx = qx; by = qy;
                }
                curX = outX; curY = outY;
            }
            var last = route[^1];
            minDistSq = MathF.Min(minDistSq, PointToSegmentDistanceSq(wx, wy, curX, curY, last.X, last.Y));
            return minDistSq;
        }
        float dax = wire.X0, day = wire.Y0;
        ComputeControlPoints(wire.X0, wire.Y0, wire.X1, wire.Y1, out float cx1, out float cy1, out float cx2, out float cy2);
        const int directSteps = 20;
        for (int i = 1; i <= directSteps; i++)
        {
            float t = i / (float)directSteps;
            EvaluateCubic(wire.X0, wire.Y0, cx1, cy1, cx2, cy2, wire.X1, wire.Y1, t, out float px, out float py);
            minDistSq = MathF.Min(minDistSq, PointToSegmentDistanceSq(wx, wy, dax, day, px, py));
            dax = px; day = py;
        }
        return minDistSq;
    }

    public static void DrawWireChevron(D2dTarget g, CanvasWire wire, UiColor color, float strokeWidth = 1.9f)
    {
        if (wire.Route is { HasChevron: true } route)
        {
            DrawChevron(g, route.ChevronPrevX, route.ChevronPrevY, route.ChevronTipX, route.ChevronTipY, color, strokeWidth);
            return;
        }
        DrawDirectionChevron(g, wire.X0, wire.Y0, wire.X1, wire.Y1, wire.Kind == CanvasWireKind.MicrophoneInput, color, strokeWidth);
    }

    public static UiPoint GetWireMidpoint(CanvasWire wire)
    {
        if (wire.Route is { HasChevron: true } route)
            return new UiPoint(route.ChevronTipX, route.ChevronTipY);
        ComputeControlPoints(wire.X0, wire.Y0, wire.X1, wire.Y1, out float cx1, out float cy1, out float cx2, out float cy2);
        EvaluateCubic(wire.X0, wire.Y0, cx1, cy1, cx2, cy2, wire.X1, wire.Y1, 0.5f, out float mx, out float my);
        return new UiPoint(mx, my);
    }

    public static void EvaluateCubic(float x0, float y0, float cx1, float cy1, float cx2, float cy2, float x1, float y1, float t, out float x, out float y)
    {
        float u = 1f - t;
        float tt = t * t;
        float uu = u * u;
        float uuu = uu * u;
        float ttt = tt * t;
        x = uuu * x0 + 3f * uu * t * cx1 + 3f * u * tt * cx2 + ttt * x1;
        y = uuu * y0 + 3f * uu * t * cy1 + 3f * u * tt * cy2 + ttt * y1;
    }

    public static void DrawDirectionChevron(D2dTarget g, float x0, float y0, float x1, float y1, bool reverseToLeft, UiColor color, float strokeWidth = 1.9f)
    {
        ComputeControlPoints(x0, y0, x1, y1, out float cx1, out float cy1, out float cx2, out float cy2);
        float t = reverseToLeft ? 0.16f : 0.84f;
        float dt = reverseToLeft ? -0.04f : 0.04f;
        EvaluateCubic(x0, y0, cx1, cy1, cx2, cy2, x1, y1, t, out float tipX, out float tipY);
        EvaluateCubic(x0, y0, cx1, cy1, cx2, cy2, x1, y1, Math.Clamp(t - dt, 0f, 1f), out float prevX, out float prevY);
        DrawChevron(g, prevX, prevY, tipX, tipY, color, strokeWidth);
    }

    public static void DrawChevron(D2dTarget g, float prevX, float prevY, float tipX, float tipY, UiColor color, float strokeWidth)
    {
        float vx = tipX - prevX;
        float vy = tipY - prevY;
        float len = MathF.Sqrt(vx * vx + vy * vy);
        if (len < 0.001f) return;
        vx /= len;
        vy /= len;
        float nx = -vy;
        float ny = vx;
        const float wingLen = 5.5f;
        const float wingSpread = 3.8f;
        float backX = tipX - vx * wingLen;
        float backY = tipY - vy * wingLen;
        g.DrawLine(backX + nx * wingSpread, backY + ny * wingSpread, tipX, tipY, color, strokeWidth);
        g.DrawLine(backX - nx * wingSpread, backY - ny * wingSpread, tipX, tipY, color, strokeWidth);
    }
}

internal static class AppsCanvasPalette
{
    private static readonly UiColor[] DarkDeviceColors =
    [
        UiColor.FromRgb(0x60, 0xA5, 0xFA), // Sky Blue
        UiColor.FromRgb(0xA7, 0x8B, 0xFA), // Violet
        UiColor.FromRgb(0xFB, 0x92, 0x3C), // Warm Orange
        UiColor.FromRgb(0x38, 0xBD, 0xF8), // Cyan
        UiColor.FromRgb(0xF4, 0x72, 0xB6), // Rose
        UiColor.FromRgb(0xFB, 0xBF, 0x24), // Amber
        UiColor.FromRgb(0x81, 0x8C, 0xF8), // Indigo
    ];

    private static readonly UiColor[] LightDeviceColors =
    [
        UiColor.FromRgb(0x25, 0x63, 0xEB), // Blue
        UiColor.FromRgb(0x7C, 0x3A, 0xED), // Violet
        UiColor.FromRgb(0xEA, 0x58, 0x0C), // Orange
        UiColor.FromRgb(0x02, 0x84, 0xC7), // Cyan
        UiColor.FromRgb(0xDB, 0x27, 0x77), // Rose
        UiColor.FromRgb(0xD9, 0x77, 0x06), // Amber
        UiColor.FromRgb(0x4F, 0x46, 0xE5), // Indigo
    ];

    public static UiColor MicWireColor(UiThemePalette t) =>
        t.IsDark ? UiColor.FromRgb(0x34, 0xD3, 0x99) : UiColor.FromRgb(0x05, 0x96, 0x69);

    public static UiColor DeviceWireColor(UiThemePalette t, Flow flow, string stableKey, bool isSystemDefault)
    {
        if (flow == Flow.Capture) return MicWireColor(t);
        if (isSystemDefault) return t.Accent;
        var palette = t.IsDark ? DarkDeviceColors : LightDeviceColors;
        uint hash = 2166136261u;
        for (int i = 0; i < stableKey.Length; i++)
        {
            hash ^= char.ToUpperInvariant(stableKey[i]);
            hash *= 16777619u;
        }
        return palette[hash % (uint)palette.Length];
    }

    public static UiIcon ClassifyDeviceIcon(Flow flow, string id, string rawName)
    {
#if SONICROUTE_PHONE
        if (id.StartsWith(ExternalAudioBridge.AirPlaySourcePrefix, StringComparison.Ordinal)) return UiIcon.AirPlay;
        if (AndroidOutputIdentity.IsPhoneOutput(id) || id == AndroidAudioSession.SourcePhoneOutputId) return UiIcon.Phone;
#endif
        if (flow == Flow.Capture) return UiIcon.Microphone;
        if (AudioService.IsSystemDefault(id) || rawName.Contains("HDMI", StringComparison.OrdinalIgnoreCase)
            || rawName.Contains("Display", StringComparison.OrdinalIgnoreCase))
            return UiIcon.Monitor;
        if (rawName.Contains("head", StringComparison.OrdinalIgnoreCase)
            || rawName.Contains("ear", StringComparison.OrdinalIgnoreCase)
            || rawName.Contains("耳机") || rawName.Contains("耳機")
            || rawName.Contains("蓝牙") || rawName.Contains("Bluetooth", StringComparison.OrdinalIgnoreCase))
            return UiIcon.Headphones;
        return UiIcon.Speaker;
    }

    public static (string Primary, string Secondary) SplitFriendlyName(string rawName)
    {
        string full = rawName ?? "";
        int split = full.IndexOf(" (", StringComparison.Ordinal);
        if (split > 0 && full.EndsWith(")", StringComparison.Ordinal))
            return (full[..split].Trim(), full.Substring(split + 2, full.Length - split - 3).Trim());
        return (full.Trim(), "");
    }
}
