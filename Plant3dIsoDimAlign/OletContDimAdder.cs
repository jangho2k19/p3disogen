using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using Autodesk.ProcessPower.PlantInstance;

namespace Plant3dIsoDimAlign
{
    internal static class OletContDimAdder
    {
        private const double EndpointProximity = 10.0;
        private const double DimOffset = 15.0;
        private const double CollinearAngleTol = 0.20; // ~11.5 deg
        private const double PcfCoordMatchTolMm = 5.0;
        private const double PcfElbowMatchTolMm = 1.5;

        private static readonly Regex CoordERegex = new Regex(@"\b([EW])\s*([+-]?\d+(?:\.\d+)?)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex CoordNRegex = new Regex(@"\b([NS])\s*([+-]?\d+(?:\.\d+)?)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex CoordElRegex = new Regex(@"\bEL\s*([+-]?\d+(?:\.\d+)?)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private sealed class PipeSeg
        {
            public Point2d A { get; set; }
            public Point2d B { get; set; }
        }

        private sealed class ContText
        {
            public Point2d Pos { get; set; }
            public string RawText { get; set; }
            public bool IsCont { get; set; }
            public bool HasCoord { get; set; }
            public Point3d Coord3d { get; set; }
            public bool HasEl { get; set; }
            public double El { get; set; }
        }

        private sealed class ExistingDimInfo
        {
            public Point2d P13 { get; set; }
            public Point2d P14 { get; set; }
            public double Angle { get; set; }
        }

        /// <summary>
        /// Detects any undimensioned pipe segment running from a Continuation Olet to an Elbow
        /// (a known Plant 3D 2024 engine omission) and inserts a matching isometric RotatedDimension
        /// from the pipe end at the continuation Olet to the Elbow center.
        /// </summary>
        public static int AddMissingOletContinuationDims(Database db)
        {
            if (db == null) throw new ArgumentNullException(nameof(db));

            int added = 0;

            using (Transaction tr = db.TransactionManager.StartTransaction())
            {
                var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
                var ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForRead);

                var contOlets = new List<Point2d>();
                var elbows = new List<Point2d>();
                var pipes = new List<PipeSeg>();
                var texts = new List<ContText>();
                var existingDims = new List<ExistingDimInfo>();
                var annoBoxes = new List<Point2d>();

                ObjectId templateDimStyle = ObjectId.Null;
                string templateLayer = "Dimension";
                Autodesk.AutoCAD.Colors.Color templateColor = null;

                foreach (ObjectId id in ms)
                {
                    DBObject obj = tr.GetObject(id, OpenMode.ForRead);

                    if (obj is BlockReference br)
                    {
                        string bname = GetEffectiveBlockName(br, tr);
                        string lay = br.Layer ?? string.Empty;
                        var pt = new Point2d(br.Position.X, br.Position.Y);

                        if (lay.Equals("Continuation", StringComparison.OrdinalIgnoreCase)
                            && bname.StartsWith("Olet", StringComparison.OrdinalIgnoreCase))
                        {
                            contOlets.Add(pt);
                        }
                        else if (bname.StartsWith("Elbow", StringComparison.OrdinalIgnoreCase))
                        {
                            elbows.Add(pt);
                        }
                        else if (bname.Equals("AnnoRect", StringComparison.OrdinalIgnoreCase))
                        {
                            annoBoxes.Add(pt);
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
                                if (a.GetDistanceTo(b) > 1.0)
                                {
                                    pipes.Add(new PipeSeg { A = a, B = b });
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
                            if (a.GetDistanceTo(b) > 1.0)
                            {
                                pipes.Add(new PipeSeg { A = a, B = b });
                            }
                        }
                    }
                    else if (obj is MText mt)
                    {
                        string plain = StripMTextFormatting(mt.Text ?? string.Empty);
                        if (plain.IndexOf("EL", StringComparison.OrdinalIgnoreCase) >= 0
                            || plain.IndexOf("CONT", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            texts.Add(ParseContText(new Point2d(mt.Location.X, mt.Location.Y), plain));
                        }
                    }
                    else if (obj is Dimension dim)
                    {
                        if (templateDimStyle.IsNull)
                        {
                            templateDimStyle = dim.DimensionStyle;
                            templateLayer = dim.Layer ?? "Dimension";
                            templateColor = dim.Color;
                        }

                        if (dim is RotatedDimension rdim)
                        {
                            existingDims.Add(new ExistingDimInfo
                            {
                                P13 = new Point2d(rdim.XLine1Point.X, rdim.XLine1Point.Y),
                                P14 = new Point2d(rdim.XLine2Point.X, rdim.XLine2Point.Y),
                                Angle = NormalizeAngle(rdim.Rotation)
                            });
                        }
                        else if (dim is AlignedDimension adim)
                        {
                            var p13 = new Point2d(adim.XLine1Point.X, adim.XLine1Point.Y);
                            var p14 = new Point2d(adim.XLine2Point.X, adim.XLine2Point.Y);
                            existingDims.Add(new ExistingDimInfo
                            {
                                P13 = p13,
                                P14 = p14,
                                Angle = NormalizeAngle(Math.Atan2(p14.Y - p13.Y, p14.X - p13.X))
                            });
                        }
                    }
                }

                if (contOlets.Count == 0 || pipes.Count == 0 || elbows.Count == 0)
                {
                    tr.Commit();
                    return 0;
                }

                var toCreate = new List<(Point2d pipeEnd, Point2d elbowPt, double lengthMm)>();

                foreach (Point2d oletPt in contOlets)
                {
                    if (!TryFindPipeAndElbow(oletPt, pipes, elbows, out Point2d pipeEnd, out Point2d elbowPt))
                    {
                        continue;
                    }

                    if (IsAlreadyDimensioned(pipeEnd, elbowPt, existingDims))
                    {
                        continue;
                    }

                    if (!TryResolveLengthMm(oletPt, pipeEnd, elbowPt, texts, out double lengthMm) || lengthMm < 1.0)
                    {
                        continue;
                    }

                    toCreate.Add((pipeEnd, elbowPt, lengthMm));
                }

                if (toCreate.Count > 0)
                {
                    ms.UpgradeOpen();
                    foreach (var item in toCreate)
                    {
                        double dx = item.elbowPt.X - item.pipeEnd.X;
                        double dy = item.elbowPt.Y - item.pipeEnd.Y;
                        double rot = Math.Atan2(dy, dx);
                        double normRot = NormalizeAngle(rot);

                        Vector2d extDir;
                        double obliqueRad;

                        if (Math.Abs(normRot - Math.PI * 0.5) < 0.15)
                        {
                            // Vertical pipe: prefer down-left (-0.866, -0.5) or down-right (+0.866, -0.5)
                            // choosing the side further from annotation boxes and other pipes.
                            var leftDir = new Vector2d(-Math.Cos(Math.PI / 6.0), -Math.Sin(Math.PI / 6.0));
                            var rightDir = new Vector2d(Math.Cos(Math.PI / 6.0), -Math.Sin(Math.PI / 6.0));
                            double midX = 0.5 * (item.pipeEnd.X + item.elbowPt.X);
                            double midY = 0.5 * (item.pipeEnd.Y + item.elbowPt.Y);
                            var leftProbe = new Point2d(midX + leftDir.X * DimOffset, midY + leftDir.Y * DimOffset);
                            var rightProbe = new Point2d(midX + rightDir.X * DimOffset, midY + rightDir.Y * DimOffset);

                            double leftScore = MinClearance(leftProbe, annoBoxes, pipes, item.pipeEnd, item.elbowPt);
                            double rightScore = MinClearance(rightProbe, annoBoxes, pipes, item.pipeEnd, item.elbowPt);

                            if (leftScore >= rightScore)
                            {
                                extDir = leftDir;
                                obliqueRad = -Math.PI / 3.0; // -60 deg from 90 deg -> 30/210 deg iso axis
                            }
                            else
                            {
                                extDir = rightDir;
                                obliqueRad = Math.PI / 3.0; // +60 deg from 90 deg -> 150/330 deg iso axis
                            }
                        }
                        else
                        {
                            // Non-vertical isometric pipe: extend straight up (0, 1).
                            extDir = new Vector2d(0.0, 1.0);
                            obliqueRad = Math.PI * 0.5;
                        }

                        var x1 = new Point3d(item.pipeEnd.X, item.pipeEnd.Y, 0.0);
                        var x2 = new Point3d(item.elbowPt.X, item.elbowPt.Y, 0.0);
                        var dimPt = new Point3d(
                            item.elbowPt.X + extDir.X * DimOffset,
                            item.elbowPt.Y + extDir.Y * DimOffset,
                            0.0);

                        string dimText = Math.Round(item.lengthMm).ToString(CultureInfo.InvariantCulture);

                        var rdim = new RotatedDimension(rot, x1, x2, dimPt, dimText, templateDimStyle);
                        rdim.Oblique = obliqueRad;
                        rdim.Layer = templateLayer;
                        if (templateColor != null)
                        {
                            rdim.Color = templateColor;
                        }

                        ms.AppendEntity(rdim);
                        tr.AddNewlyCreatedDBObject(rdim, true);
                        rdim.RecomputeDimensionBlock(true);
                        added++;
                    }
                }

                tr.Commit();
            }

            return added;
        }

        private static string GetEffectiveBlockName(BlockReference br, Transaction tr)
        {
            if (br.IsDynamicBlock && !br.DynamicBlockTableRecord.IsNull)
            {
                var dynRec = tr.GetObject(br.DynamicBlockTableRecord, OpenMode.ForRead) as BlockTableRecord;
                if (dynRec != null) return dynRec.Name ?? string.Empty;
            }
            return br.Name ?? string.Empty;
        }

        private static bool TryFindPipeAndElbow(
            Point2d oletPt,
            List<PipeSeg> pipes,
            List<Point2d> elbows,
            out Point2d pipeEnd,
            out Point2d elbowPt)
        {
            pipeEnd = default(Point2d);
            elbowPt = default(Point2d);

            PipeSeg bestPipe = null;
            Point2d bestPipeEnd = default(Point2d);
            Point2d bestOtherEnd = default(Point2d);
            double bestDist = EndpointProximity;

            foreach (PipeSeg seg in pipes)
            {
                double dA = oletPt.GetDistanceTo(seg.A);
                double dB = oletPt.GetDistanceTo(seg.B);
                if (dA < bestDist && IsAligned(oletPt, seg.A, seg.B))
                {
                    bestDist = dA;
                    bestPipe = seg;
                    bestPipeEnd = seg.A;
                    bestOtherEnd = seg.B;
                }
                if (dB < bestDist && IsAligned(oletPt, seg.B, seg.A))
                {
                    bestDist = dB;
                    bestPipe = seg;
                    bestPipeEnd = seg.B;
                    bestOtherEnd = seg.A;
                }
            }

            if (bestPipe == null)
            {
                return false;
            }

            double bestElbowDist = EndpointProximity;
            bool foundElbow = false;
            foreach (Point2d eb in elbows)
            {
                double d = bestOtherEnd.GetDistanceTo(eb);
                if (d < bestElbowDist && IsAligned(bestPipeEnd, bestOtherEnd, eb))
                {
                    bestElbowDist = d;
                    elbowPt = eb;
                    foundElbow = true;
                }
            }

            if (!foundElbow)
            {
                return false;
            }

            pipeEnd = bestPipeEnd;
            return true;
        }

        private static bool IsAligned(Point2d a, Point2d b, Point2d c)
        {
            Vector2d v1 = b - a;
            Vector2d v2 = c - b;
            double l1 = v1.Length;
            double l2 = v2.Length;
            if (l1 < 1e-4 || l2 < 1e-4) return true;
            double dot = (v1.X * v2.X + v1.Y * v2.Y) / (l1 * l2);
            return dot > 0.90;
        }

        private static bool IsAlreadyDimensioned(Point2d p1, Point2d p2, List<ExistingDimInfo> dims)
        {
            double segAng = NormalizeAngle(Math.Atan2(p2.Y - p1.Y, p2.X - p1.X));
            double dx = p2.X - p1.X;
            double dy = p2.Y - p1.Y;
            double segLen = Math.Sqrt(dx * dx + dy * dy);
            if (segLen < 1e-4) return true;
            double ux = dx / segLen;
            double uy = dy / segLen;

            foreach (ExistingDimInfo dim in dims)
            {
                double diff = Math.Abs(segAng - dim.Angle);
                if (diff > Math.PI * 0.5) diff = Math.PI - diff;
                if (diff > CollinearAngleTol) continue;

                double a1x = dim.P13.X - p1.X;
                double a1y = dim.P13.Y - p1.Y;
                double a2x = dim.P14.X - p1.X;
                double a2y = dim.P14.Y - p1.Y;
                if (Math.Abs(a1x * uy - a1y * ux) > 12.0 || Math.Abs(a2x * uy - a2y * ux) > 12.0)
                {
                    continue;
                }

                double t1 = a1x * ux + a1y * uy;
                double t2 = a2x * ux + a2y * uy;
                double overlap = Math.Min(segLen, Math.Max(t1, t2)) - Math.Max(0.0, Math.Min(t1, t2));
                if (overlap > segLen * 0.5)
                {
                    return true;
                }
            }

            return false;
        }

        private static bool TryResolveLengthMm(
            Point2d oletPt,
            Point2d pipeEnd,
            Point2d elbowPt,
            List<ContText> texts,
            out double lengthMm)
        {
            lengthMm = 0.0;

            ContText nearestCont = texts
                .Where(t => t.IsCont && (t.HasCoord || t.HasEl))
                .OrderBy(t => t.Pos.GetDistanceTo(oletPt))
                .FirstOrDefault(t => t.Pos.GetDistanceTo(oletPt) < 50.0);

            // 1. Primary: exact 3D pipe-end to elbow-center distance from the most recent PCF.
            if (nearestCont != null && nearestCont.HasCoord)
            {
                if (TryLookupPipeToElbowLengthFromPcf(nearestCont.Coord3d, out lengthMm))
                {
                    return true;
                }
            }

            // 2. Fallback: for vertical pipe, compute elevation difference from drawing MTEXTs.
            if (nearestCont != null && nearestCont.HasEl && Math.Abs(elbowPt.X - pipeEnd.X) < 1.0)
            {
                var otherEls = texts
                    .Where(t => t != nearestCont && t.HasEl && Math.Abs(t.El - nearestCont.El) > 1.0)
                    .Select(t => Math.Abs(t.El - nearestCont.El))
                    .Distinct()
                    .ToList();

                if (otherEls.Count == 1)
                {
                    lengthMm = otherEls[0];
                    return true;
                }
            }

            return false;
        }

        private static bool TryLookupPipeToElbowLengthFromPcf(Point3d contCoord, out double lengthMm)
        {
            lengthMm = 0.0;
            foreach (string pcfPath in GetCandidatePcfFiles())
            {
                try
                {
                    if (TryFindPipeToElbowInPcfFile(pcfPath, contCoord, out lengthMm))
                    {
                        return true;
                    }
                }
                catch
                {
                    // Ignore unreadable/locked PCF files.
                }
            }
            return false;
        }

        private static IEnumerable<string> GetCandidatePcfFiles()
        {
            var dirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            string projDir = TryGetPlantProjectFolder();
            if (!string.IsNullOrEmpty(projDir))
            {
                string isoRoot = Path.Combine(projDir, "Isometric");
                if (Directory.Exists(isoRoot))
                {
                    foreach (string styleDir in Directory.GetDirectories(isoRoot))
                    {
                        string pcfDir = Path.Combine(styleDir, "PCFs");
                        if (Directory.Exists(pcfDir)) dirs.Add(pcfDir);
                    }
                }
            }

            const string fallbackPcfDir = @"D:\PLANT3D\MK\MK\Isometric\Vican-BORDER\PCFs";
            if (Directory.Exists(fallbackPcfDir))
            {
                dirs.Add(fallbackPcfDir);
            }

            var files = new List<FileInfo>();
            foreach (string dir in dirs)
            {
                try
                {
                    files.AddRange(new DirectoryInfo(dir).GetFiles("*.pcf"));
                }
                catch
                {
                    // Ignore inaccessible dirs.
                }
            }

            return files
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .Take(5)
                .Select(f => f.FullName);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static string TryGetPlantProjectFolder()
        {
            try
            {
                var proj = PlantApplication.CurrentProject;
                return proj != null ? proj.ProjectFolderPath : null;
            }
            catch
            {
                return null;
            }
        }

        private static bool TryFindPipeToElbowInPcfFile(string pcfPath, Point3d contCoord, out double lengthMm)
        {
            lengthMm = 0.0;
            string[] lines = File.ReadAllLines(pcfPath);

            var pipes = new List<(Point3d p1, Point3d p2)>();
            var elbows = new List<(Point3d p1, Point3d p2, Point3d center)>();

            int i = 0;
            while (i < lines.Length)
            {
                string line = lines[i];
                if (line.Length > 0 && !char.IsWhiteSpace(line[0]))
                {
                    string key = line.Trim();
                    if (key.Equals("PIPE", StringComparison.OrdinalIgnoreCase))
                    {
                        var pts = new List<Point3d>();
                        bool isCont = false;
                        int j = i + 1;
                        while (j < lines.Length && (lines[j].Length == 0 || char.IsWhiteSpace(lines[j][0])))
                        {
                            string t = lines[j].Trim();
                            if (t.StartsWith("END-POINT", StringComparison.OrdinalIgnoreCase) && TryParsePcfPoint(t, out Point3d p))
                            {
                                pts.Add(p);
                            }
                            else if (t.Equals("CONTINUATION", StringComparison.OrdinalIgnoreCase))
                            {
                                isCont = true;
                            }
                            j++;
                        }
                        if (!isCont && pts.Count >= 2)
                        {
                            pipes.Add((pts[0], pts[1]));
                        }
                        i = j;
                        continue;
                    }
                    else if (key.Equals("ELBOW", StringComparison.OrdinalIgnoreCase))
                    {
                        var pts = new List<Point3d>();
                        Point3d? center = null;
                        bool isCont = false;
                        int j = i + 1;
                        while (j < lines.Length && (lines[j].Length == 0 || char.IsWhiteSpace(lines[j][0])))
                        {
                            string t = lines[j].Trim();
                            if (t.StartsWith("END-POINT", StringComparison.OrdinalIgnoreCase) && TryParsePcfPoint(t, out Point3d p))
                            {
                                pts.Add(p);
                            }
                            else if (t.StartsWith("CENTRE-POINT", StringComparison.OrdinalIgnoreCase) && TryParsePcfPoint(t, out Point3d c))
                            {
                                center = c;
                            }
                            else if (t.Equals("CONTINUATION", StringComparison.OrdinalIgnoreCase))
                            {
                                isCont = true;
                            }
                            j++;
                        }
                        if (!isCont && pts.Count >= 2 && center.HasValue)
                        {
                            elbows.Add((pts[0], pts[1], center.Value));
                        }
                        i = j;
                        continue;
                    }
                }
                i++;
            }

            foreach (var pipe in pipes)
            {
                Point3d? matchedContEnd = null;
                Point3d otherEnd = default(Point3d);

                if (pipe.p1.DistanceTo(contCoord) <= PcfCoordMatchTolMm)
                {
                    matchedContEnd = pipe.p1;
                    otherEnd = pipe.p2;
                }
                else if (pipe.p2.DistanceTo(contCoord) <= PcfCoordMatchTolMm)
                {
                    matchedContEnd = pipe.p2;
                    otherEnd = pipe.p1;
                }

                if (!matchedContEnd.HasValue) continue;

                foreach (var eb in elbows)
                {
                    if (eb.p1.DistanceTo(otherEnd) <= PcfElbowMatchTolMm
                        || eb.p2.DistanceTo(otherEnd) <= PcfElbowMatchTolMm)
                    {
                        lengthMm = matchedContEnd.Value.DistanceTo(eb.center);
                        return true;
                    }
                }
            }

            return false;
        }

        private static bool TryParsePcfPoint(string trimmedLine, out Point3d pt)
        {
            pt = default(Point3d);
            string[] parts = trimmedLine.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 4) return false;
            if (double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double x)
                && double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out double y)
                && double.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out double z))
            {
                pt = new Point3d(x, y, z);
                return true;
            }
            return false;
        }

        private static ContText ParseContText(Point2d pos, string plain)
        {
            var res = new ContText
            {
                Pos = pos,
                RawText = plain,
                IsCont = plain.IndexOf("CONT", StringComparison.OrdinalIgnoreCase) >= 0
            };

            Match mE = CoordERegex.Match(plain);
            Match mN = CoordNRegex.Match(plain);
            Match mEl = CoordElRegex.Match(plain);

            if (mEl.Success && double.TryParse(mEl.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double el))
            {
                res.HasEl = true;
                res.El = el;
            }

            if (mE.Success && mN.Success && res.HasEl
                && double.TryParse(mE.Groups[2].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double ew)
                && double.TryParse(mN.Groups[2].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double ns))
            {
                double x = mE.Groups[1].Value.Equals("W", StringComparison.OrdinalIgnoreCase) ? -ew : ew;
                double y = mN.Groups[1].Value.Equals("S", StringComparison.OrdinalIgnoreCase) ? -ns : ns;
                res.HasCoord = true;
                res.Coord3d = new Point3d(x, y, res.El);
            }

            return res;
        }

        private static string StripMTextFormatting(string s)
        {
            if (string.IsNullOrEmpty(s)) return string.Empty;
            string t = s.Replace("\\P", "\n").Replace("\\p", "\n");
            t = Regex.Replace(t, @"\\[A-Za-z][^;]*;", " ");
            t = t.Replace("{", " ").Replace("}", " ");
            return t;
        }

        private static double MinClearance(
            Point2d probe,
            List<Point2d> annoBoxes,
            List<PipeSeg> pipes,
            Point2d selfA,
            Point2d selfB)
        {
            double minD = double.MaxValue;
            foreach (Point2d b in annoBoxes)
            {
                double d = probe.GetDistanceTo(b);
                if (d < minD) minD = d;
            }
            foreach (PipeSeg p in pipes)
            {
                if ((p.A.GetDistanceTo(selfA) < 1.0 && p.B.GetDistanceTo(selfB) < 6.0)
                    || (p.B.GetDistanceTo(selfA) < 1.0 && p.A.GetDistanceTo(selfB) < 6.0))
                {
                    continue;
                }
                double d = DistPointToSegment(probe, p.A, p.B);
                if (d < minD) minD = d;
            }
            return minD;
        }

        private static double DistPointToSegment(Point2d p, Point2d a, Point2d b)
        {
            Vector2d ab = b - a;
            double len2 = ab.X * ab.X + ab.Y * ab.Y;
            if (len2 < 1e-6) return p.GetDistanceTo(a);
            double t = ((p.X - a.X) * ab.X + (p.Y - a.Y) * ab.Y) / len2;
            t = Math.Max(0.0, Math.Min(1.0, t));
            var proj = new Point2d(a.X + t * ab.X, a.Y + t * ab.Y);
            return p.GetDistanceTo(proj);
        }

        private static double NormalizeAngle(double a)
        {
            a = a % Math.PI;
            if (a < 0.0) a += Math.PI;
            if (a >= Math.PI) a -= Math.PI;
            return a;
        }
    }
}
