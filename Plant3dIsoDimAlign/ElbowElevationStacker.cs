using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;

namespace Plant3dIsoDimAlign
{
    internal static class ElbowElevationStacker
    {
        private const double ElbowMatchTol = 6.0;
        private const double ElbowExtExpand = 2.5;
        private const double TailMatchTol = 2.5;
        private const double GroupSubAnnoXAlignTol = 2.5;
        private const double GroupSubAnnoMaxGapY = 10.0;
        private const double LeaderPad = 1.2;
        private const double PipeClearance = 1.5;

        private static readonly Regex IntItemRegex =
            new Regex(@"^\d+$", RegexOptions.Compiled);

        private static readonly Regex StandaloneElevRegex =
            new Regex(@"^(?:[\u2104]\s*)?EL\s*[+-]?\s*\d+(?:[\d.'""\s/-]*\d(?:""|')?)?$",
                RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private sealed class ElbowInfo
        {
            public Point2d Pos { get; set; }
            public Extents3d Ext { get; set; }
            public bool HasExt { get; set; }
        }

        private sealed class ItemBoxInfo
        {
            public BlockReference Br { get; set; }
            public Extents3d Ext { get; set; }
            public Point2d Center { get; set; }
        }

        private sealed class ElevInfo
        {
            public Entity Ent { get; set; }
            public Extents3d Ext { get; set; }
            public double Height { get; set; }
        }

        private sealed class OtherAnnoInfo
        {
            public Entity Ent { get; set; }
            public Extents3d Ext { get; set; }
        }

        private sealed class LeaderInfo
        {
            public MLeader Ml { get; set; }
            public int LineIdx { get; set; }
            public Point3d Tip { get; set; }
            public Point3d Tail { get; set; }
            public int VertexCount { get; set; }
            public int TotalLineCount { get; set; }
        }

        private sealed class MatchedElev
        {
            public ElevInfo Elev { get; set; }
            public LeaderInfo Leader { get; set; }
            public int ElbowIdx { get; set; }
        }

        private sealed class MatchedItem
        {
            public ItemBoxInfo Item { get; set; }
            public LeaderInfo Leader { get; set; }
            public int ElbowIdx { get; set; }
            public List<OtherAnnoInfo> SubAnnos { get; set; }
        }

        /// <summary>
        /// Stacks any elbow's standalone elevation label (EL +... / EL -...) directly underneath
        /// that elbow's boxed BOM item label ([N], left-aligned), sharing a single clean leader line.
        /// </summary>
        public static int StackElbowElevations(BlockTableRecord ms, Transaction tr)
        {
            if (ms == null) throw new ArgumentNullException(nameof(ms));
            if (tr == null) throw new ArgumentNullException(nameof(tr));

            var elbows = new List<ElbowInfo>();
            var itemBoxes = new List<ItemBoxInfo>();
            var elevTexts = new List<ElevInfo>();
            var otherAnnos = new List<OtherAnnoInfo>();
            var leaders = new List<LeaderInfo>();
            var pipes = new List<(Point2d A, Point2d B)>();

            // Pass 1: Collect ModelSpace entities (read-only).
            foreach (ObjectId id in ms)
            {
                DBObject obj = tr.GetObject(id, OpenMode.ForRead);

                if (obj is BlockReference br)
                {
                    string bname = GetEffectiveBlockName(br, tr);
                    string lay = br.Layer ?? string.Empty;

                    if (!lay.Equals("Continuation", StringComparison.OrdinalIgnoreCase)
                        && (bname.StartsWith("Elbow", StringComparison.OrdinalIgnoreCase)
                            || bname.StartsWith("Bend", StringComparison.OrdinalIgnoreCase)))
                    {
                        bool hasExt = TryGetExtents(br, out Extents3d elbowExt);
                        elbows.Add(new ElbowInfo
                        {
                            Pos = new Point2d(br.Position.X, br.Position.Y),
                            Ext = elbowExt,
                            HasExt = hasExt
                        });
                    }
                    else if (bname.StartsWith("AnnoRect", StringComparison.OrdinalIgnoreCase)
                             && HasIntegerAttribute(br, tr)
                             && TryGetExtents(br, out Extents3d boxExt))
                    {
                        itemBoxes.Add(new ItemBoxInfo
                        {
                            Br = br,
                            Ext = boxExt,
                            Center = new Point2d(
                                0.5 * (boxExt.MinPoint.X + boxExt.MaxPoint.X),
                                0.5 * (boxExt.MinPoint.Y + boxExt.MaxPoint.Y))
                        });
                    }
                    else if (bname.StartsWith("Anno", StringComparison.OrdinalIgnoreCase)
                             && TryGetExtents(br, out Extents3d annoExt))
                    {
                        otherAnnos.Add(new OtherAnnoInfo
                        {
                            Ent = br,
                            Ext = annoExt
                        });
                    }
                }
                else if (obj is MText mt)
                {
                    if (!TryGetExtents(mt, out Extents3d mtExt)) continue;

                    string rawContents = mt.Contents ?? string.Empty;
                    string rawText = mt.Text ?? rawContents;
                    bool isMultiLine = rawContents.IndexOf("\\P", StringComparison.OrdinalIgnoreCase) >= 0
                        || rawText.IndexOf('\n') >= 0
                        || rawText.IndexOf('\r') >= 0
                        || rawText.IndexOf("\\P", StringComparison.OrdinalIgnoreCase) >= 0;

                    string plain = StripMTextFormatting(rawText).Trim();

                    if (!isMultiLine && StandaloneElevRegex.IsMatch(plain))
                    {
                        elevTexts.Add(new ElevInfo
                        {
                            Ent = mt,
                            Ext = mtExt,
                            Height = Math.Max(mt.TextHeight, mtExt.MaxPoint.Y - mtExt.MinPoint.Y)
                        });
                    }
                    else if (IsAnnotationLayer(mt.Layer) && !IsEndConnectionBlock(plain))
                    {
                        otherAnnos.Add(new OtherAnnoInfo
                        {
                            Ent = mt,
                            Ext = mtExt
                        });
                    }
                }
                else if (obj is DBText dt)
                {
                    if (!TryGetExtents(dt, out Extents3d dtExt)) continue;

                    string rawText = dt.TextString ?? string.Empty;
                    bool isMultiLine = rawText.IndexOf('\n') >= 0
                        || rawText.IndexOf('\r') >= 0
                        || rawText.IndexOf("\\P", StringComparison.OrdinalIgnoreCase) >= 0;
                    string plain = rawText.Trim();

                    if (!isMultiLine && StandaloneElevRegex.IsMatch(plain))
                    {
                        elevTexts.Add(new ElevInfo
                        {
                            Ent = dt,
                            Ext = dtExt,
                            Height = Math.Max(dt.Height, dtExt.MaxPoint.Y - dtExt.MinPoint.Y)
                        });
                    }
                    else if (IsAnnotationLayer(dt.Layer) && !IsEndConnectionBlock(plain))
                    {
                        otherAnnos.Add(new OtherAnnoInfo
                        {
                            Ent = dt,
                            Ext = dtExt
                        });
                    }
                }
                else if (obj is MLeader ml && ml.ContentType == ContentType.NoneContent)
                {
                    var lineInfos = new List<(int lineIdx, Point3d tip, Point3d tail, int vc)>();
                    try
                    {
                        foreach (int lIdx in ml.GetLeaderIndexes())
                        {
                            foreach (int lineIdx in ml.GetLeaderLineIndexes(lIdx))
                            {
                                int vc = ml.VerticesCount(lineIdx);
                                if (vc >= 2)
                                {
                                    lineInfos.Add((lineIdx, ml.GetVertex(lineIdx, 0), ml.GetVertex(lineIdx, vc - 1), vc));
                                }
                            }
                        }
                    }
                    catch
                    {
                        continue;
                    }

                    int totalCount = lineInfos.Count;
                    foreach (var li in lineInfos)
                    {
                        leaders.Add(new LeaderInfo
                        {
                            Ml = ml,
                            LineIdx = li.lineIdx,
                            Tip = li.tip,
                            Tail = li.tail,
                            VertexCount = li.vc,
                            TotalLineCount = totalCount
                        });
                    }
                }
                else if (obj is Polyline pl)
                {
                    string lay = pl.Layer ?? string.Empty;
                    if ((lay.Equals("Pipe", StringComparison.OrdinalIgnoreCase)
                         || lay.Equals("Pipe Small Bore", StringComparison.OrdinalIgnoreCase))
                        && pl.NumberOfVertices >= 2)
                    {
                        for (int v = 0; v < pl.NumberOfVertices - 1; v++)
                        {
                            Point2d a = pl.GetPoint2dAt(v);
                            Point2d b = pl.GetPoint2dAt(v + 1);
                            if (a.GetDistanceTo(b) > 0.5)
                            {
                                pipes.Add((a, b));
                            }
                        }
                    }
                }
                else if (obj is Line ln)
                {
                    string lay = ln.Layer ?? string.Empty;
                    if (lay.Equals("Pipe", StringComparison.OrdinalIgnoreCase)
                        || lay.Equals("Pipe Small Bore", StringComparison.OrdinalIgnoreCase))
                    {
                        var a = new Point2d(ln.StartPoint.X, ln.StartPoint.Y);
                        var b = new Point2d(ln.EndPoint.X, ln.EndPoint.Y);
                        if (a.GetDistanceTo(b) > 0.5)
                        {
                            pipes.Add((a, b));
                        }
                    }
                }
            }

            if (elbows.Count == 0 || itemBoxes.Count == 0 || elevTexts.Count == 0 || leaders.Count == 0)
            {
                return 0;
            }

            // Pass 2: Match leaders to standalone elevation texts, item boxes, and elbows.
            var matchedElevs = new List<MatchedElev>();
            foreach (ElevInfo elev in elevTexts)
            {
                LeaderInfo bestLeader = null;
                double bestDist = TailMatchTol;

                foreach (LeaderInfo li in leaders)
                {
                    if (li.TotalLineCount != 1) continue;
                    var tail2d = new Point2d(li.Tail.X, li.Tail.Y);
                    double d = DistToBox(tail2d, elev.Ext);
                    if (d <= bestDist)
                    {
                        bestDist = d;
                        bestLeader = li;
                    }
                }

                if (bestLeader == null) continue;

                var bestTail2d = new Point2d(bestLeader.Tail.X, bestLeader.Tail.Y);
                bool touchesItemBox = false;
                foreach (ItemBoxInfo box in itemBoxes)
                {
                    if (DistToBox(bestTail2d, box.Ext) <= TailMatchTol)
                    {
                        touchesItemBox = true;
                        break;
                    }
                }
                if (touchesItemBox) continue;

                var tip2d = new Point2d(bestLeader.Tip.X, bestLeader.Tip.Y);
                int elbowIdx = FindNearestElbowIndex(tip2d, elbows);
                if (elbowIdx < 0) continue;

                matchedElevs.Add(new MatchedElev
                {
                    Elev = elev,
                    Leader = bestLeader,
                    ElbowIdx = elbowIdx
                });
            }

            if (matchedElevs.Count == 0)
            {
                return 0;
            }

            var matchedItems = new List<MatchedItem>();
            foreach (ItemBoxInfo box in itemBoxes)
            {
                var subAnnos = FindSubAnnosBelow(box, otherAnnos);
                Extents3d combinedBox = box.Ext;
                foreach (OtherAnnoInfo sub in subAnnos)
                {
                    combinedBox = UnionExtents(combinedBox, sub.Ext);
                }

                LeaderInfo bestLeader = null;
                double bestDist = TailMatchTol;

                foreach (LeaderInfo li in leaders)
                {
                    var tail2d = new Point2d(li.Tail.X, li.Tail.Y);
                    double d = DistToBox(tail2d, box.Ext);
                    double dComb = subAnnos.Count > 0 ? DistToBox(tail2d, combinedBox) : d;
                    double minD = Math.Min(d, dComb);
                    if (minD <= bestDist)
                    {
                        bestDist = minD;
                        bestLeader = li;
                    }
                }

                if (bestLeader == null) continue;

                var tip2d = new Point2d(bestLeader.Tip.X, bestLeader.Tip.Y);
                int elbowIdx = FindNearestElbowIndex(tip2d, elbows);
                if (elbowIdx < 0) continue;

                // Keep only sub-annotations that are not clearly attached to a different leader.
                var filteredSubs = new List<OtherAnnoInfo>();
                foreach (OtherAnnoInfo sub in subAnnos)
                {
                    bool attachedToOther = false;
                    foreach (LeaderInfo li in leaders)
                    {
                        if (li.Ml.ObjectId == bestLeader.Ml.ObjectId) continue;
                        var t2d = new Point2d(li.Tail.X, li.Tail.Y);
                        if (DistToBox(t2d, sub.Ext) <= TailMatchTol)
                        {
                            attachedToOther = true;
                            break;
                        }
                    }
                    if (!attachedToOther)
                    {
                        filteredSubs.Add(sub);
                    }
                }

                matchedItems.Add(new MatchedItem
                {
                    Item = box,
                    Leader = bestLeader,
                    ElbowIdx = elbowIdx,
                    SubAnnos = filteredSubs
                });
            }

            if (matchedItems.Count == 0)
            {
                return 0;
            }

            // Pass 3: Pair and stack elevations under item boxes sharing the same elbow.
            var usedItems = new HashSet<ObjectId>();
            var usedElevs = new HashSet<ObjectId>();
            var usedLeaders = new HashSet<ObjectId>();
            var usedSubAnnos = new HashSet<ObjectId>();
            int stackedCount = 0;

            foreach (MatchedElev me in matchedElevs)
            {
                if (usedElevs.Contains(me.Elev.Ent.ObjectId)) continue;
                if (usedLeaders.Contains(me.Leader.Ml.ObjectId)) continue;

                MatchedItem mi = null;
                foreach (MatchedItem candidate in matchedItems)
                {
                    if (candidate.ElbowIdx != me.ElbowIdx) continue;
                    if (usedItems.Contains(candidate.Item.Br.ObjectId)) continue;
                    if (usedLeaders.Contains(candidate.Leader.Ml.ObjectId)) continue;
                    if (candidate.Leader.Ml.ObjectId == me.Leader.Ml.ObjectId) continue;
                    mi = candidate;
                    break;
                }

                if (mi == null) continue;

                ElbowInfo elbow = elbows[me.ElbowIdx];
                Extents3d boxExt = mi.Item.Ext;
                Extents3d elExt = me.Elev.Ext;

                double elW = elExt.MaxPoint.X - elExt.MinPoint.X;
                double elH = elExt.MaxPoint.Y - elExt.MinPoint.Y;
                double rowGap = Math.Max(0.8, Math.Min(2.0, elH * 0.35));

                double targetElMinX = boxExt.MinPoint.X;
                double targetElMaxY = boxExt.MinPoint.Y - rowGap;
                double targetElMinY = targetElMaxY - elH;
                double targetElMaxX = targetElMinX + elW;

                // Check if proposed elevation rect collides with the elbow or nearby pipe runs.
                double nudgeY = 0.0;
                if (mi.Item.Center.Y >= elbow.Pos.Y
                    && RectHitsElbowOrPipe(targetElMinX, targetElMinY, targetElMaxX, targetElMaxY, elbow.Pos, pipes, PipeClearance))
                {
                    double maxNudge = elH + rowGap + 3.0;
                    double foundNudge = elH + rowGap + PipeClearance;
                    for (double test = 1.0; test <= maxNudge + 0.01; test += 0.5)
                    {
                        if (!RectHitsElbowOrPipe(
                                targetElMinX, targetElMinY + test, targetElMaxX, targetElMaxY + test,
                                elbow.Pos, pipes, PipeClearance))
                        {
                            foundNudge = test;
                            break;
                        }
                    }
                    nudgeY = foundNudge;
                }

                if (nudgeY > 0.01)
                {
                    mi.Item.Br.UpgradeOpen();
                    mi.Item.Br.TransformBy(Matrix3d.Displacement(new Vector3d(0.0, nudgeY, 0.0)));
                    boxExt = ShiftExtents(boxExt, 0.0, nudgeY);
                    targetElMinY += nudgeY;
                    targetElMaxY += nudgeY;
                }

                double dx = targetElMinX - elExt.MinPoint.X;
                double dy = targetElMaxY - elExt.MaxPoint.Y;
                me.Elev.Ent.UpgradeOpen();
                me.Elev.Ent.TransformBy(Matrix3d.Displacement(new Vector3d(dx, dy, 0.0)));

                Extents3d newElExt = TryGetExtents(me.Elev.Ent, out Extents3d refreshedElExt)
                    ? refreshedElExt
                    : ShiftExtents(elExt, dx, dy);

                Extents3d groupExt = UnionExtents(boxExt, newElExt);

                // Shift any pre-existing grouped sub-annotations below EL +... so there is no overlap.
                double subShiftY = -(elH + rowGap) + nudgeY;
                foreach (OtherAnnoInfo sub in mi.SubAnnos)
                {
                    if (usedSubAnnos.Contains(sub.Ent.ObjectId)) continue;
                    if (sub.Ent.ObjectId == me.Elev.Ent.ObjectId) continue;

                    sub.Ent.UpgradeOpen();
                    sub.Ent.TransformBy(Matrix3d.Displacement(new Vector3d(0.0, subShiftY, 0.0)));
                    Extents3d newSubExt = TryGetExtents(sub.Ent, out Extents3d refreshedSub)
                        ? refreshedSub
                        : ShiftExtents(sub.Ext, 0.0, subShiftY);
                    groupExt = UnionExtents(groupExt, newSubExt);
                    usedSubAnnos.Add(sub.Ent.ObjectId);
                }

                // Reconnect itemLeader tail cleanly to the combined group's outer edge.
                Point3d tip = mi.Leader.Tip;
                var tip2d = new Point2d(tip.X, tip.Y);
                Point2d newTail2d = ComputeLeaderTail(tip2d, boxExt, newElExt, groupExt);
                var newTail = new Point3d(newTail2d.X, newTail2d.Y, tip.Z);

                MLeader itemMl = mi.Leader.Ml;
                int lineIdx = mi.Leader.LineIdx;
                itemMl.UpgradeOpen();
                if (itemMl.EnableLanding)
                {
                    itemMl.EnableLanding = false;
                }
                while (itemMl.VerticesCount(lineIdx) > 1)
                {
                    itemMl.RemoveLastVertex(lineIdx);
                }
                itemMl.SetFirstVertex(lineIdx, tip);
                itemMl.AddLastVertex(lineIdx, newTail);

                // Erase the now-redundant elevation leader.
                me.Leader.Ml.UpgradeOpen();
                me.Leader.Ml.Erase(true);

                usedItems.Add(mi.Item.Br.ObjectId);
                usedElevs.Add(me.Elev.Ent.ObjectId);
                usedLeaders.Add(mi.Leader.Ml.ObjectId);
                usedLeaders.Add(me.Leader.Ml.ObjectId);
                stackedCount++;
            }

            return stackedCount;
        }

        private static Point2d ComputeLeaderTail(
            Point2d tip2d,
            Extents3d boxExt,
            Extents3d elExt,
            Extents3d groupExt)
        {
            double gMinX = groupExt.MinPoint.X;
            double gMinY = groupExt.MinPoint.Y;
            double gMaxX = groupExt.MaxPoint.X;
            double gMaxY = groupExt.MaxPoint.Y;

            double elMidY = 0.5 * (elExt.MinPoint.Y + elExt.MaxPoint.Y);
            double boxMidY = 0.5 * (boxExt.MinPoint.Y + boxExt.MaxPoint.Y);
            double lowY = Math.Min(elMidY, boxMidY);
            double highY = Math.Max(elMidY, boxMidY);

            // Elbow to the right of the group.
            if (tip2d.X > gMaxX + LeaderPad)
            {
                if (tip2d.Y > boxExt.MinPoint.Y)
                {
                    var boxRight = new Point2d(boxExt.MaxPoint.X + LeaderPad, boxMidY);
                    if (!SegmentIntersectsRect(
                            boxRight, tip2d,
                            elExt.MinPoint.X - 0.5, elExt.MinPoint.Y - 0.5,
                            elExt.MaxPoint.X + 0.5, elExt.MaxPoint.Y + 0.5))
                    {
                        return boxRight;
                    }
                }
                return new Point2d(gMaxX + LeaderPad, Clamp(tip2d.Y, lowY, highY));
            }

            // Elbow to the left of the group.
            if (tip2d.X < gMinX - LeaderPad)
            {
                return new Point2d(gMinX - LeaderPad, Clamp(tip2d.Y, lowY, highY));
            }

            // Elbow below the group.
            if (tip2d.Y < gMinY)
            {
                double x = (gMaxX - gMinX > 2.0)
                    ? Clamp(tip2d.X, gMinX + 1.0, gMaxX - 1.0)
                    : 0.5 * (gMinX + gMaxX);
                return new Point2d(x, gMinY - LeaderPad);
            }

            // Elbow above the group.
            if (tip2d.Y > gMaxY)
            {
                return new Point2d(0.5 * (boxExt.MinPoint.X + boxExt.MaxPoint.X), gMaxY + LeaderPad);
            }

            // Fallback: closest point on the expanded group perimeter.
            double expMinX = gMinX - LeaderPad;
            double expMinY = gMinY - LeaderPad;
            double expMaxX = gMaxX + LeaderPad;
            double expMaxY = gMaxY + LeaderPad;

            double cx = Clamp(tip2d.X, expMinX, expMaxX);
            double cy = Clamp(tip2d.Y, expMinY, expMaxY);
            double dLeft = Math.Abs(cx - expMinX);
            double dRight = Math.Abs(expMaxX - cx);
            double dBottom = Math.Abs(cy - expMinY);
            double dTop = Math.Abs(expMaxY - cy);
            double minD = Math.Min(Math.Min(dLeft, dRight), Math.Min(dBottom, dTop));

            if (minD == dRight) return new Point2d(expMaxX, cy);
            if (minD == dLeft) return new Point2d(expMinX, cy);
            if (minD == dBottom) return new Point2d(cx, expMinY);
            return new Point2d(cx, expMaxY);
        }

        private static List<OtherAnnoInfo> FindSubAnnosBelow(ItemBoxInfo box, List<OtherAnnoInfo> otherAnnos)
        {
            var result = new List<OtherAnnoInfo>();
            double boxW = box.Ext.MaxPoint.X - box.Ext.MinPoint.X;

            foreach (OtherAnnoInfo other in otherAnnos)
            {
                double gapY = box.Ext.MinPoint.Y - other.Ext.MaxPoint.Y;
                if (gapY < -0.5 || gapY > GroupSubAnnoMaxGapY) continue;

                double leftDiff = Math.Abs(other.Ext.MinPoint.X - box.Ext.MinPoint.X);
                double overlapX = Math.Min(box.Ext.MaxPoint.X, other.Ext.MaxPoint.X)
                                - Math.Max(box.Ext.MinPoint.X, other.Ext.MinPoint.X);
                double otherW = other.Ext.MaxPoint.X - other.Ext.MinPoint.X;
                double minW = Math.Max(0.1, Math.Min(boxW, otherW));

                if (leftDiff <= GroupSubAnnoXAlignTol || overlapX > 0.5 * minW)
                {
                    result.Add(other);
                }
            }

            return result;
        }

        private static int FindNearestElbowIndex(Point2d tip, List<ElbowInfo> elbows)
        {
            int bestIdx = -1;
            double bestDist = double.MaxValue;

            for (int i = 0; i < elbows.Count; i++)
            {
                ElbowInfo e = elbows[i];
                double dPos = tip.GetDistanceTo(e.Pos);
                bool matches = dPos <= ElbowMatchTol
                    || (e.HasExt && DistToBox(tip, e.Ext) <= ElbowExtExpand);

                if (matches && dPos < bestDist)
                {
                    bestDist = dPos;
                    bestIdx = i;
                }
            }

            return bestIdx;
        }

        private static bool HasIntegerAttribute(BlockReference br, Transaction tr)
        {
            if (br.AttributeCollection == null) return false;
            foreach (ObjectId attId in br.AttributeCollection)
            {
                if (tr.GetObject(attId, OpenMode.ForRead) is AttributeReference att)
                {
                    string val = (att.TextString ?? string.Empty).Trim();
                    if (IntItemRegex.IsMatch(val))
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        private static bool IsAnnotationLayer(string layer)
        {
            if (string.IsNullOrEmpty(layer)) return false;
            return layer.Equals("AT_ISO_ANNO", StringComparison.OrdinalIgnoreCase)
                || layer.Equals("Annotation", StringComparison.OrdinalIgnoreCase)
                || layer.Equals("0", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsEndConnectionBlock(string plain)
        {
            if (string.IsNullOrEmpty(plain)) return false;
            return plain.IndexOf("CONT. ON", StringComparison.OrdinalIgnoreCase) >= 0
                || plain.IndexOf("CONN. TO", StringComparison.OrdinalIgnoreCase) >= 0
                || plain.IndexOf("OPEN END", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static string GetEffectiveBlockName(BlockReference br, Transaction tr)
        {
            if (br.IsDynamicBlock && !br.DynamicBlockTableRecord.IsNull)
            {
                if (tr.GetObject(br.DynamicBlockTableRecord, OpenMode.ForRead) is BlockTableRecord dynRec)
                {
                    return dynRec.Name ?? string.Empty;
                }
            }
            return br.Name ?? string.Empty;
        }

        private static bool TryGetExtents(Entity ent, out Extents3d ext)
        {
            ext = default(Extents3d);
            try
            {
                ext = ent.GeometricExtents;
                return ext.MaxPoint.X >= ext.MinPoint.X && ext.MaxPoint.Y >= ext.MinPoint.Y;
            }
            catch
            {
                return false;
            }
        }

        private static Extents3d ShiftExtents(Extents3d ext, double dx, double dy)
        {
            return new Extents3d(
                new Point3d(ext.MinPoint.X + dx, ext.MinPoint.Y + dy, ext.MinPoint.Z),
                new Point3d(ext.MaxPoint.X + dx, ext.MaxPoint.Y + dy, ext.MaxPoint.Z));
        }

        private static Extents3d UnionExtents(Extents3d a, Extents3d b)
        {
            return new Extents3d(
                new Point3d(
                    Math.Min(a.MinPoint.X, b.MinPoint.X),
                    Math.Min(a.MinPoint.Y, b.MinPoint.Y),
                    Math.Min(a.MinPoint.Z, b.MinPoint.Z)),
                new Point3d(
                    Math.Max(a.MaxPoint.X, b.MaxPoint.X),
                    Math.Max(a.MaxPoint.Y, b.MaxPoint.Y),
                    Math.Max(a.MaxPoint.Z, b.MaxPoint.Z)));
        }

        private static double DistToBox(Point2d pt, Extents3d ext)
        {
            double dx = 0.0;
            if (pt.X < ext.MinPoint.X) dx = ext.MinPoint.X - pt.X;
            else if (pt.X > ext.MaxPoint.X) dx = pt.X - ext.MaxPoint.X;

            double dy = 0.0;
            if (pt.Y < ext.MinPoint.Y) dy = ext.MinPoint.Y - pt.Y;
            else if (pt.Y > ext.MaxPoint.Y) dy = pt.Y - ext.MaxPoint.Y;

            return Math.Sqrt(dx * dx + dy * dy);
        }

        private static bool RectHitsElbowOrPipe(
            double minX, double minY, double maxX, double maxY,
            Point2d elbowPos,
            List<(Point2d A, Point2d B)> pipes,
            double clearance)
        {
            double cMinX = minX - clearance;
            double cMinY = minY - clearance;
            double cMaxX = maxX + clearance;
            double cMaxY = maxY + clearance;

            if (elbowPos.X >= cMinX && elbowPos.X <= cMaxX && elbowPos.Y >= cMinY && elbowPos.Y <= cMaxY)
            {
                return true;
            }

            foreach (var seg in pipes)
            {
                if (SegmentIntersectsRect(seg.A, seg.B, cMinX, cMinY, cMaxX, cMaxY))
                {
                    return true;
                }
            }

            return false;
        }

        // Liang-Barsky segment-vs-AABB intersection test.
        private static bool SegmentIntersectsRect(
            Point2d a, Point2d b,
            double minX, double minY, double maxX, double maxY)
        {
            double dx = b.X - a.X;
            double dy = b.Y - a.Y;
            double t0 = 0.0;
            double t1 = 1.0;

            double[] p = { -dx, dx, -dy, dy };
            double[] q = { a.X - minX, maxX - a.X, a.Y - minY, maxY - a.Y };

            for (int i = 0; i < 4; i++)
            {
                if (Math.Abs(p[i]) < 1e-12)
                {
                    if (q[i] < 0.0) return false;
                }
                else
                {
                    double t = q[i] / p[i];
                    if (p[i] < 0.0)
                    {
                        if (t > t1) return false;
                        if (t > t0) t0 = t;
                    }
                    else
                    {
                        if (t < t0) return false;
                        if (t < t1) t1 = t;
                    }
                }
            }

            return t0 <= t1;
        }

        private static double Clamp(double val, double min, double max)
        {
            if (val < min) return min;
            if (val > max) return max;
            return val;
        }

        private static string StripMTextFormatting(string s)
        {
            if (string.IsNullOrEmpty(s)) return string.Empty;
            string r = Regex.Replace(s, @"\\[A-Za-z][^;]*;", string.Empty);
            r = r.Replace("{", string.Empty).Replace("}", string.Empty);
            return r;
        }
    }
}
