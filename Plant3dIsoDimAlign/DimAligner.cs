using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;

namespace Plant3dIsoDimAlign
{
    internal static class DimAligner
    {
        private const double AnchorTolerance = 0.5;
        private const double GasketGapTolerance = 2.0;
        private const double SymbolClearanceTol = 10.0;
        private const double MinOffset = 0.01;
        private const double MinDelta = 0.5;
        private const double MinOuterOffset = 15.0;
        private const double OuterRowStep = 9.0;
        private const double OuterFloorTrigger = 9.5;
        private const string SpoolPrefixPlaceholder = "ISO-L-0000-0000-0";
        private const double ParallelAngleTol = 0.174533; // ~10 degrees
        private const double SameDirDotMin = 0.95;
        private const double MinDotUN = 1e-4;
        private const int MaxPasses = 10;

        private sealed class DimRecord
        {
            public ObjectId Id { get; set; }
            public Point2d P10 { get; set; }
            public Point2d P11 { get; set; }
            public Point2d P13 { get; set; }
            public Point2d P14 { get; set; }
            public double Angle { get; set; }
            public Vector2d Dir { get; set; }
            public Vector2d Normal { get; set; }
            public Vector2d UnitExt { get; set; }
            public double DotUN { get; set; }
        }

        public static int AlignDatabase(Database db, string drawingStem = null, Document activeDoc = null)
        {
            if (db == null) throw new ArgumentNullException(nameof(db));

            int addedOletDims = OletContDimAdder.AddMissingOletContinuationDims(db);

            var movedIds = new HashSet<ObjectId>();
            bool resetTextOblique = false;
            int fixedLeaders = 0;
            int stackedElbowElevs = 0;
            int updatedSpools = 0;

            using (Transaction tr = db.TransactionManager.StartTransaction())
            {
                resetTextOblique = ZeroIsoDimTextOblique(db, tr);
                var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
                var ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForRead);
                fixedLeaders = FixShortMLeaderStubs(ms, tr);
                stackedElbowElevs = ElbowElevationStacker.StackElbowElevations(ms, tr);
                if (!string.IsNullOrWhiteSpace(drawingStem))
                {
                    updatedSpools = ReplaceSpoolPlaceholders(bt, tr, drawingStem);
                    updatedSpools += DeduplicateSpoolBoxes(ms, tr, drawingStem);
                    updatedSpools += RewriteContOnLabels(ms, tr, drawingStem, activeDoc);
                }

                var recs = new List<DimRecord>();
                foreach (ObjectId id in ms)
                {
                    var ent = tr.GetObject(id, OpenMode.ForRead);
                    if (!TryCreateRecord(ent, out DimRecord rec))
                    {
                        continue;
                    }
                    recs.Add(rec);
                }

                // First normalize any outermost dimension that Plant 3D bumped above 15 mm
                // back down to exact 15 mm (or maxInner + 9 mm if multiple inner rows exist).
                for (int i = 0; i < recs.Count; i++)
                {
                    DimRecord r1 = recs[i];
                    if (!IsOutermost(i, recs))
                    {
                        continue;
                    }

                    double centerOff = Math.Max(OffsetFrom(r1, r1.P13), OffsetFrom(r1, r1.P14));
                    double maxInnerOff = GetMaxInnerOffset(i, recs);
                    double targetOff = maxInnerOff > 0.0
                        ? Math.Max(MinOuterOffset, maxInnerOff + OuterRowStep)
                        : MinOuterOffset;

                    if (centerOff > targetOff + MinDelta)
                    {
                        double delta = targetOff - centerOff; // negative: pull inward
                        var offset = new Vector3d(r1.UnitExt.X * delta, r1.UnitExt.Y * delta, 0.0);

                        var dim = (Dimension)tr.GetObject(r1.Id, OpenMode.ForWrite);
                        ShiftDimension(dim, offset);
                        dim.RecomputeDimensionBlock(true);

                        r1.P10 = new Point2d(r1.P10.X + offset.X, r1.P10.Y + offset.Y);
                        r1.P11 = new Point2d(r1.P11.X + offset.X, r1.P11.Y + offset.Y);

                        movedIds.Add(r1.Id);
                    }
                }

                for (int pass = 0; pass < MaxPasses; pass++)
                {
                    bool changed = false;

                    for (int i = 0; i < recs.Count; i++)
                    {
                        DimRecord r1 = recs[i];
                        if (!IsOutermost(i, recs))
                        {
                            continue;
                        }

                        double maxDelta = 0.0;
                        double centerOff = Math.Max(OffsetFrom(r1, r1.P13), OffsetFrom(r1, r1.P14));
                        if (centerOff < OuterFloorTrigger)
                        {
                            double floorDelta = Math.Min(MinOuterOffset - centerOff, OuterRowStep);
                            if (floorDelta > maxDelta)
                            {
                                maxDelta = floorDelta;
                            }
                        }

                        for (int j = 0; j < recs.Count; j++)
                        {
                            if (i == j) continue;
                            DimRecord r2 = recs[j];
                            if (!SameExtDir(r1.UnitExt, r2.UnitExt))
                            {
                                continue;
                            }

                            if (!IsParallel(r1.Angle, r2.Angle) && TryGetSharedAnchor(r1, r2, out Point2d shared))
                            {
                                double delta = OffsetFrom(r2, shared) - OffsetFrom(r1, shared);
                                if (delta > maxDelta)
                                {
                                    maxDelta = delta;
                                }
                            }
                            else if (TryGetCollinearAdjacentPoint(r1, r2, out Point2d adjPt))
                            {
                                double delta = OffsetFrom(r2, adjPt) - OffsetFrom(r1, adjPt);
                                if (delta > maxDelta)
                                {
                                    maxDelta = delta;
                                }
                            }
                        }

                        if (maxDelta > MinDelta)
                        {
                            var offset = new Vector3d(r1.UnitExt.X * maxDelta, r1.UnitExt.Y * maxDelta, 0.0);

                            var dim = (Dimension)tr.GetObject(r1.Id, OpenMode.ForWrite);
                            ShiftDimension(dim, offset);
                            dim.RecomputeDimensionBlock(true);

                            r1.P10 = new Point2d(r1.P10.X + offset.X, r1.P10.Y + offset.Y);
                            r1.P11 = new Point2d(r1.P11.X + offset.X, r1.P11.Y + offset.Y);

                            movedIds.Add(r1.Id);
                            changed = true;
                        }
                    }

                    if (!changed)
                    {
                        break;
                    }
                }

                if (resetTextOblique)
                {
                    foreach (DimRecord r in recs)
                    {
                        if (!movedIds.Contains(r.Id))
                        {
                            var dim = (Dimension)tr.GetObject(r.Id, OpenMode.ForWrite);
                            dim.RecomputeDimensionBlock(true);
                        }
                    }
                }

                tr.Commit();
            }

            return movedIds.Count + addedOletDims + fixedLeaders + stackedElbowElevs + updatedSpools + (resetTextOblique ? 1 : 0);
        }

        private static int ReplaceSpoolPlaceholders(BlockTable bt, Transaction tr, string drawingStem)
        {
            string cleanStem = drawingStem.Trim();
            if (IsoNamer.TryExtractCopyStrippedStem(cleanStem, out string stripped, out _)
                && !string.IsNullOrEmpty(stripped))
            {
                cleanStem = stripped;
            }

            if (string.IsNullOrEmpty(cleanStem)
                || string.Equals(cleanStem, SpoolPrefixPlaceholder, StringComparison.OrdinalIgnoreCase))
            {
                return 0;
            }

            var placeholderRx = new Regex(
                Regex.Escape(SpoolPrefixPlaceholder) + @"([A-Za-z]+)(?![A-Za-z0-9_-])",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            var stemRx = new Regex(
                Regex.Escape(cleanStem) + @"([A-Za-z]+)(?![A-Za-z0-9_-])",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

            // Pass 1: collect all distinct spool suffixes on this sheet so each sheet
            // always starts from A, B, C, ... in ascending spool order.
            var foundSuffixes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            CollectSpoolSuffixes(bt, tr, placeholderRx, foundSuffixes);

            Regex activeRx = placeholderRx;
            bool fallbackRawPlaceholder = true;
            if (foundSuffixes.Count == 0)
            {
                CollectSpoolSuffixes(bt, tr, stemRx, foundSuffixes);
                if (foundSuffixes.Count > 0)
                {
                    activeRx = stemRx;
                    fallbackRawPlaceholder = false;
                }
            }

            Dictionary<string, string> suffixMap = null;
            if (foundSuffixes.Count > 0)
            {
                var ordered = new List<string>(foundSuffixes);
                ordered.Sort(CompareAlphaSuffix);

                suffixMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                bool anyRemapped = false;
                for (int i = 0; i < ordered.Count; i++)
                {
                    string targetSuffix = IndexToAlphaSuffix(i);
                    suffixMap[ordered[i]] = targetSuffix;
                    if (!string.Equals(ordered[i], targetSuffix, StringComparison.Ordinal))
                    {
                        anyRemapped = true;
                    }
                }

                // If we are only inspecting already-named stem spools and they are already A, B, C..., nothing to do.
                if (ReferenceEquals(activeRx, stemRx) && !anyRemapped)
                {
                    return 0;
                }
            }

            Func<string, string> transform = (string val) =>
            {
                if (string.IsNullOrEmpty(val)) return val;
                string result = val;
                if (suffixMap != null)
                {
                    result = activeRx.Replace(result, m =>
                    {
                        string oldSuffix = m.Groups[1].Value;
                        string newSuffix = suffixMap.TryGetValue(oldSuffix, out string mapped)
                            ? mapped
                            : oldSuffix.ToUpperInvariant();
                        return cleanStem + newSuffix;
                    });
                }
                if (fallbackRawPlaceholder
                    && result.IndexOf(SpoolPrefixPlaceholder, StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    result = ReplaceAllIgnoreCase(result, SpoolPrefixPlaceholder, cleanStem);
                }
                return result;
            };

            // Pass 2: apply replacements across all non-xref BlockTableRecords.
            int count = 0;
            foreach (ObjectId btrId in bt)
            {
                var btr = tr.GetObject(btrId, OpenMode.ForRead) as BlockTableRecord;
                if (btr == null || btr.IsFromExternalReference) continue;

                foreach (ObjectId id in btr)
                {
                    DBObject obj = tr.GetObject(id, OpenMode.ForRead);
                    if (obj is Table tbl)
                    {
                        bool upgraded = false;
                        for (int r = 0; r < tbl.Rows.Count; r++)
                        {
                            for (int c = 0; c < tbl.Columns.Count; c++)
                            {
                                string val = tbl.Cells[r, c].GetTextString(FormatOption.ForEditing);
                                if (string.IsNullOrEmpty(val)) val = tbl.Cells[r, c].TextString ?? string.Empty;
                                string updated = transform(val);
                                if (!string.Equals(updated, val, StringComparison.Ordinal))
                                {
                                    if (!upgraded) { tbl.UpgradeOpen(); upgraded = true; }
                                    Cell cell = tbl.Cells[r, c];
                                    if ((cell.State & CellStates.ContentLocked) != 0)
                                    {
                                        cell.State = cell.State & ~CellStates.ContentLocked;
                                    }
                                    cell.TextString = updated;
                                    count++;
                                }
                            }
                        }
                        if (upgraded)
                        {
                            try { tbl.RecomputeTableBlock(true); } catch { }
                            try { tbl.GenerateLayout(); } catch { }
                            try { tbl.RecordGraphicsModified(true); } catch { }
                        }
                    }
                    else if (obj is BlockReference br && br.AttributeCollection != null)
                    {
                        foreach (ObjectId attId in br.AttributeCollection)
                        {
                            if (!(tr.GetObject(attId, OpenMode.ForRead) is AttributeReference att)) continue;
                            string val = att.TextString ?? string.Empty;
                            string updated = transform(val);
                            if (!string.Equals(updated, val, StringComparison.Ordinal))
                            {
                                att.UpgradeOpen();
                                att.TextString = updated;
                                count++;
                            }
                        }
                    }
                    else if (obj is MText mt)
                    {
                        string val = mt.Contents ?? string.Empty;
                        string updated = transform(val);
                        if (!string.Equals(updated, val, StringComparison.Ordinal))
                        {
                            mt.UpgradeOpen();
                            mt.Contents = updated;
                            count++;
                        }
                    }
                    else if (obj is DBText dt)
                    {
                        string val = dt.TextString ?? string.Empty;
                        string updated = transform(val);
                        if (!string.Equals(updated, val, StringComparison.Ordinal))
                        {
                            dt.UpgradeOpen();
                            dt.TextString = updated;
                            count++;
                        }
                    }
                }
            }
            return count;
        }

        private static void CollectSpoolSuffixes(
            BlockTable bt,
            Transaction tr,
            Regex rx,
            HashSet<string> suffixes)
        {
            foreach (ObjectId btrId in bt)
            {
                var btr = tr.GetObject(btrId, OpenMode.ForRead) as BlockTableRecord;
                if (btr == null || btr.IsFromExternalReference) continue;

                foreach (ObjectId id in btr)
                {
                    DBObject obj = tr.GetObject(id, OpenMode.ForRead);
                    if (obj is Table tbl)
                    {
                        for (int r = 0; r < tbl.Rows.Count; r++)
                        {
                            for (int c = 0; c < tbl.Columns.Count; c++)
                            {
                                string val = tbl.Cells[r, c].GetTextString(FormatOption.ForEditing);
                                if (string.IsNullOrEmpty(val)) val = tbl.Cells[r, c].TextString ?? string.Empty;
                                AddMatches(rx, val, suffixes);
                            }
                        }
                    }
                    else if (obj is BlockReference br && br.AttributeCollection != null)
                    {
                        foreach (ObjectId attId in br.AttributeCollection)
                        {
                            if (!(tr.GetObject(attId, OpenMode.ForRead) is AttributeReference att)) continue;
                            AddMatches(rx, att.TextString, suffixes);
                        }
                    }
                    else if (obj is MText mt)
                    {
                        AddMatches(rx, mt.Contents, suffixes);
                    }
                    else if (obj is DBText dt)
                    {
                        AddMatches(rx, dt.TextString, suffixes);
                    }
                }
            }
        }

        private static void AddMatches(Regex rx, string text, HashSet<string> suffixes)
        {
            if (string.IsNullOrEmpty(text)) return;
            foreach (Match m in rx.Matches(text))
            {
                if (m.Success && m.Groups.Count > 1 && m.Groups[1].Length > 0)
                {
                    suffixes.Add(m.Groups[1].Value.ToUpperInvariant());
                }
            }
        }

        private static int CompareAlphaSuffix(string a, string b)
        {
            int lenCmp = a.Length.CompareTo(b.Length);
            if (lenCmp != 0) return lenCmp;
            return string.Compare(a, b, StringComparison.OrdinalIgnoreCase);
        }

        private static string IndexToAlphaSuffix(int index)
        {
            var chars = new Stack<char>();
            int n = index;
            while (n >= 0)
            {
                chars.Push((char)('A' + (n % 26)));
                n = (n / 26) - 1;
            }
            return new string(chars.ToArray());
        }

        // Plant 3D fires PropertyChangeScheme again when a spool continues onto a branch
        // or crosses themes (e.g. Default -> Small Bore). Keep only the first box per
        // unique spool ID (at the start of the spool on the main run) and erase duplicates
        // along with their attached leader.
        private static int DeduplicateSpoolBoxes(BlockTableRecord ms, Transaction tr, string drawingStem)
        {
            string cleanStem = drawingStem.Trim();
            if (IsoNamer.TryExtractCopyStrippedStem(cleanStem, out string stripped, out _)
                && !string.IsNullOrEmpty(stripped))
            {
                cleanStem = stripped;
            }
            if (string.IsNullOrEmpty(cleanStem)) return 0;

            var spoolRx = new Regex(
                Regex.Escape(cleanStem) + @"[A-Za-z]+(?![A-Za-z0-9_-])",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

            var seenSpools = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var dupBoxes = new List<Tuple<BlockReference, Extents3d>>();
            var leaders = new List<MLeader>();

            foreach (ObjectId id in ms)
            {
                DBObject obj = tr.GetObject(id, OpenMode.ForRead);
                if (obj is MLeader ml)
                {
                    leaders.Add(ml);
                }
                else if (obj is BlockReference br && br.AttributeCollection != null)
                {
                    bool isSpoolBlock = br.Name != null
                        && br.Name.StartsWith("AnnoDoubleRect", StringComparison.OrdinalIgnoreCase);
                    string spoolId = null;
                    foreach (ObjectId attId in br.AttributeCollection)
                    {
                        if (tr.GetObject(attId, OpenMode.ForRead) is AttributeReference att
                            && !string.IsNullOrEmpty(att.TextString))
                        {
                            Match m = spoolRx.Match(att.TextString);
                            if (m.Success)
                            {
                                spoolId = m.Value.ToUpperInvariant();
                                break;
                            }
                        }
                    }

                    if (spoolId == null && !isSpoolBlock) continue;
                    if (spoolId == null) continue;

                    if (!seenSpools.Add(spoolId))
                    {
                        try
                        {
                            Extents3d ext = br.GeometricExtents;
                            dupBoxes.Add(Tuple.Create(br, ext));
                        }
                        catch
                        {
                            dupBoxes.Add(Tuple.Create(br, new Extents3d(br.Position, br.Position)));
                        }
                    }
                }
            }

            if (dupBoxes.Count == 0) return 0;

            int erased = 0;
            var erasedLeaders = new HashSet<ObjectId>();
            const double tol = 0.6;

            foreach (var dup in dupBoxes)
            {
                BlockReference br = dup.Item1;
                Extents3d ext = dup.Item2;
                double minX = ext.MinPoint.X - tol;
                double minY = ext.MinPoint.Y - tol;
                double maxX = ext.MaxPoint.X + tol;
                double maxY = ext.MaxPoint.Y + tol;

                foreach (MLeader ml in leaders)
                {
                    if (erasedLeaders.Contains(ml.ObjectId)) continue;
                    if (ml.ContentType != ContentType.NoneContent) continue;

                    bool touchesBox = false;
                    try
                    {
                        foreach (int lIdx in ml.GetLeaderIndexes())
                        {
                            foreach (int lineIdx in ml.GetLeaderLineIndexes(lIdx))
                            {
                                int vc = ml.VerticesCount(lineIdx);
                                if (vc < 1) continue;
                                Point3d tail = ml.GetVertex(lineIdx, vc - 1);
                                if (tail.X >= minX && tail.X <= maxX && tail.Y >= minY && tail.Y <= maxY)
                                {
                                    touchesBox = true;
                                    break;
                                }
                            }
                            if (touchesBox) break;
                        }
                    }
                    catch { }

                    if (touchesBox)
                    {
                        ml.UpgradeOpen();
                        ml.Erase(true);
                        erasedLeaders.Add(ml.ObjectId);
                        erased++;
                    }
                }

                br.UpgradeOpen();
                br.Erase(true);
                erased++;
            }

            return erased;
        }

        private static int RewriteContOnLabels(
            BlockTableRecord ms,
            Transaction tr,
            string drawingStem,
            Document activeDoc)
        {
            string cleanStem = drawingStem.Trim();
            if (IsoNamer.TryExtractCopyStrippedStem(cleanStem, out string stripped, out int? curSheetNum)
                && !string.IsNullOrEmpty(stripped))
            {
                cleanStem = stripped;
            }

            string currentShtNo = curSheetNum.HasValue
                ? curSheetNum.Value.ToString(CultureInfo.InvariantCulture)
                : null;

            string currentBaseNoSheet = cleanStem;
            if (!string.IsNullOrEmpty(currentShtNo)
                && cleanStem.EndsWith("-" + currentShtNo, StringComparison.OrdinalIgnoreCase))
            {
                currentBaseNoSheet = cleanStem.Substring(0, cleanStem.Length - currentShtNo.Length - 1);
            }

            var contRx = new Regex(
                @"CONT\.\s*ON(?:\r?\n|\\[Pp])([^\r\n\\}]+)(?=\r?\n|\\[Pp]|}|$)",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            var ewRx = new Regex(@"^([EW])\s*([+-]?\d+(?:\.\d+)?)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            var nsRx = new Regex(@"^([NS])\s*([+-]?\d+(?:\.\d+)?)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            var elRx = new Regex(@"^EL\s*([+-]?\d+(?:\.\d+)?)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

            int updatedCount = 0;
            foreach (ObjectId id in ms)
            {
                if (!(tr.GetObject(id, OpenMode.ForRead) is MText mt)) continue;
                string contents = mt.Contents ?? string.Empty;
                Match contMatch = contRx.Match(contents);
                if (!contMatch.Success) continue;

                System.Text.RegularExpressions.Group line2Group = contMatch.Groups[1];
                string rawLine2 = line2Group.Value.Trim();
                if (string.IsNullOrEmpty(rawLine2)) continue;
                if (rawLine2.StartsWith(IsoNamer.IsoPrefix, StringComparison.OrdinalIgnoreCase)) continue;
                if (rawLine2.StartsWith("DWG#", StringComparison.OrdinalIgnoreCase)) continue;

                // Parse optional 3D coordinates (E/W, N/S, EL) from remaining lines.
                bool hasX = false, hasY = false, hasZ = false;
                double cx = 0.0, cy = 0.0, cz = 0.0;
                string rest = contents.Substring(line2Group.Index + line2Group.Length);
                string[] restLines = Regex.Split(rest, @"\r?\n|\\[Pp]");
                foreach (string rl in restLines)
                {
                    string cleanLine = Regex.Replace(rl, @"\\[A-Za-z][^;]*;|[{}]", string.Empty).Trim();
                    Match mEw = ewRx.Match(cleanLine);
                    if (mEw.Success && double.TryParse(mEw.Groups[2].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double vx))
                    {
                        cx = string.Equals(mEw.Groups[1].Value, "W", StringComparison.OrdinalIgnoreCase) ? -vx : vx;
                        hasX = true;
                        continue;
                    }
                    Match mNs = nsRx.Match(cleanLine);
                    if (mNs.Success && double.TryParse(mNs.Groups[2].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double vy))
                    {
                        cy = string.Equals(mNs.Groups[1].Value, "S", StringComparison.OrdinalIgnoreCase) ? -vy : vy;
                        hasY = true;
                        continue;
                    }
                    Match mEl = elRx.Match(cleanLine);
                    if (mEl.Success && double.TryParse(mEl.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double vz))
                    {
                        cz = vz;
                        hasZ = true;
                    }
                }
                bool hasCoords = hasX && hasY && hasZ;

                string replacement = null;
                if (rawLine2.StartsWith("UserDefinedLine", StringComparison.OrdinalIgnoreCase))
                {
                    if (currentBaseNoSheet.StartsWith(IsoNamer.IsoPrefix, StringComparison.OrdinalIgnoreCase))
                    {
                        string targetSht = null;
                        if (!IsoNamer.TryResolveShtNoFromPcf(rawLine2, out targetSht) && hasCoords)
                        {
                            if (!IsoNamer.TryResolveContinuationShtNoFromPcf(cx, cy, cz, currentShtNo, out targetSht)
                                && activeDoc != null)
                            {
                                IsoNamer.TryParseCodeAndNumber(currentBaseNoSheet, out string curCode, out string curNum);
                                IsoNamer.TryFindContinuationShtNoInActiveDoc(activeDoc, cx, cy, cz, curCode, curNum, currentShtNo, out targetSht);
                            }
                        }
                        replacement = string.IsNullOrEmpty(targetSht)
                            ? currentBaseNoSheet
                            : $"{currentBaseNoSheet}-{IsoNamer.SanitizeSegment(targetSht)}";
                    }
                }
                else if (IsoNamer.TryParseCodeAndNumber(rawLine2, out string code, out string number))
                {
                    string targetSht = null;
                    if (hasCoords)
                    {
                        if (!IsoNamer.TryResolveContinuationShtNoFromPcf(cx, cy, cz, currentShtNo, out targetSht)
                            && activeDoc != null)
                        {
                            IsoNamer.TryFindContinuationShtNoInActiveDoc(activeDoc, cx, cy, cz, code, number, currentShtNo, out targetSht);
                        }
                    }
                    replacement = IsoNamer.BuildTargetStem(rawLine2, targetSht);
                }

                if (!string.IsNullOrEmpty(replacement)
                    && !string.Equals(replacement, rawLine2, StringComparison.Ordinal))
                {
                    mt.UpgradeOpen();
                    mt.Contents = contents.Substring(0, line2Group.Index) + replacement + contents.Substring(line2Group.Index + line2Group.Length);
                    updatedCount++;
                }
            }
            return updatedCount;
        }

        private static string ReplaceAllIgnoreCase(string input, string oldValue, string newValue)
        {
            if (string.IsNullOrEmpty(input) || string.IsNullOrEmpty(oldValue)) return input;
            var sb = new System.Text.StringBuilder(input.Length);
            int pos = 0;
            while (true)
            {
                int idx = input.IndexOf(oldValue, pos, StringComparison.OrdinalIgnoreCase);
                if (idx < 0)
                {
                    sb.Append(input, pos, input.Length - pos);
                    break;
                }
                sb.Append(input, pos, idx - pos);
                sb.Append(newValue);
                pos = idx + oldValue.Length;
            }
            return sb.ToString();
        }

        // Plant 3D occasionally inserts an extra vertex < 2*ArrowSize from a MLeader tip,
        // causing AutoCAD to suppress the arrowhead. Remove that stub vertex when safe.
        private static int FixShortMLeaderStubs(BlockTableRecord ms, Transaction tr)
        {
            int count = 0;
            foreach (ObjectId id in ms)
            {
                if (!(tr.GetObject(id, OpenMode.ForRead) is MLeader ml)) continue;
                double arrSz = ml.ArrowSize;
                if (arrSz <= 0.01) continue;
                double minSeg = arrSz * 2.0 + 0.1;

                bool modified = false;
                var lineIndices = new List<int>();
                foreach (int leaderIdx in ml.GetLeaderIndexes())
                {
                    foreach (int lineIdx in ml.GetLeaderLineIndexes(leaderIdx))
                    {
                        lineIndices.Add(lineIdx);
                    }
                }

                foreach (int lineIdx in lineIndices)
                {
                    int vCount = ml.VerticesCount(lineIdx);
                    if (vCount < 2) continue;

                    Point3d p0 = ml.GetVertex(lineIdx, 0);
                    Point3d p1 = ml.GetVertex(lineIdx, 1);
                    if (p0.DistanceTo(p1) < minSeg)
                    {
                        if (!modified)
                        {
                            ml.UpgradeOpen();
                            modified = true;
                        }
                        // Preserve exact tip p0 and remove the short stub vertex p1.
                        var kept = new List<Point3d> { p0 };
                        for (int k = 2; k < vCount; k++)
                        {
                            kept.Add(ml.GetVertex(lineIdx, k));
                        }
                        while (ml.VerticesCount(lineIdx) > 1)
                        {
                            ml.RemoveLastVertex(lineIdx);
                        }
                        ml.SetFirstVertex(lineIdx, kept[0]);
                        for (int k = 1; k < kept.Count; k++)
                        {
                            ml.AddLastVertex(lineIdx, kept[k]);
                        }
                    }
                }

                if (modified)
                {
                    count++;
                }
            }
            return count;
        }

        private static bool ZeroIsoDimTextOblique(Database db, Transaction tr)
        {
            bool changed = false;
            var tst = (TextStyleTable)tr.GetObject(db.TextStyleTableId, OpenMode.ForRead);
            foreach (ObjectId id in tst)
            {
                var rec = (TextStyleTableRecord)tr.GetObject(id, OpenMode.ForRead);
                string name = rec.Name ?? string.Empty;
                if (!name.StartsWith("AdskIsoMetric", StringComparison.OrdinalIgnoreCase)
                    && !name.StartsWith("AdskIsoImperial", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                if (Math.Abs(rec.ObliquingAngle) > 1e-4)
                {
                    rec.UpgradeOpen();
                    rec.ObliquingAngle = 0.0;
                    changed = true;
                }
            }
            return changed;
        }

        public static int AlignDwgFile(string dwgPath, Document activeDoc = null)
        {
            if (string.IsNullOrWhiteSpace(dwgPath)) throw new ArgumentNullException(nameof(dwgPath));

            string drawingStem = System.IO.Path.GetFileNameWithoutExtension(dwgPath);
            string tempSavePath = null;
            int count = 0;

            Database prevDb = HostApplicationServices.WorkingDatabase;
            using (var db = new Database(false, true))
            {
                db.ReadDwgFile(dwgPath, FileOpenMode.OpenForReadAndAllShare, true, "");
                db.CloseInput(true);

                HostApplicationServices.WorkingDatabase = db;
                try
                {
                    count = AlignDatabase(db, drawingStem, activeDoc);
                }
                finally
                {
                    HostApplicationServices.WorkingDatabase = prevDb;
                }

                if (count > 0)
                {
                    tempSavePath = System.IO.Path.Combine(
                        System.IO.Path.GetTempPath(),
                        "p3d_align_" + Guid.NewGuid().ToString("N") + ".dwg");
                    try
                    {
                        db.SaveAs(tempSavePath, DwgVersion.Current);
                    }
                    catch
                    {
                        db.SaveAs(tempSavePath, db.OriginalFileVersion);
                    }
                }
            }

            if (!string.IsNullOrEmpty(tempSavePath) && System.IO.File.Exists(tempSavePath))
            {
                try
                {
                    System.IO.File.Copy(tempSavePath, dwgPath, true);
                }
                finally
                {
                    try { System.IO.File.Delete(tempSavePath); } catch { }
                }
            }

            return count;
        }

        private static bool TryCreateRecord(DBObject obj, out DimRecord rec)
        {
            rec = null;
            Point3d p10, p11, p13, p14;
            double rawAngle;

            if (obj is RotatedDimension rdim)
            {
                p10 = rdim.DimLinePoint;
                p11 = rdim.TextPosition;
                p13 = rdim.XLine1Point;
                p14 = rdim.XLine2Point;
                rawAngle = rdim.Rotation;
            }
            else if (obj is AlignedDimension adim)
            {
                p10 = adim.DimLinePoint;
                p11 = adim.TextPosition;
                p13 = adim.XLine1Point;
                p14 = adim.XLine2Point;
                rawAngle = Math.Atan2(p14.Y - p13.Y, p14.X - p13.X);
            }
            else
            {
                return false;
            }

            double vx = p10.X - p14.X;
            double vy = p10.Y - p14.Y;
            double dist = Math.Sqrt(vx * vx + vy * vy);
            if (dist < MinOffset)
            {
                return false;
            }

            double ang = NormalizeAngle(rawAngle);
            var dir = new Vector2d(Math.Cos(ang), Math.Sin(ang));
            var normal = new Vector2d(-dir.Y, dir.X);
            var unitExt = new Vector2d(vx / dist, vy / dist);
            double dotUN = unitExt.X * normal.X + unitExt.Y * normal.Y;
            if (dotUN < 0.0)
            {
                normal = new Vector2d(-normal.X, -normal.Y);
                dotUN = -dotUN;
            }
            if (dotUN < MinDotUN)
            {
                return false;
            }

            rec = new DimRecord
            {
                Id = obj.ObjectId,
                P10 = new Point2d(p10.X, p10.Y),
                P11 = new Point2d(p11.X, p11.Y),
                P13 = new Point2d(p13.X, p13.Y),
                P14 = new Point2d(p14.X, p14.Y),
                Angle = ang,
                Dir = dir,
                Normal = normal,
                UnitExt = unitExt,
                DotUN = dotUN
            };
            return true;
        }

        private static void ShiftDimension(Dimension dim, Vector3d offset)
        {
            if (dim is RotatedDimension rdim)
            {
                rdim.DimLinePoint = rdim.DimLinePoint + offset;
            }
            else if (dim is AlignedDimension adim)
            {
                adim.DimLinePoint = adim.DimLinePoint + offset;
            }
            dim.TextPosition = dim.TextPosition + offset;
        }

        private static double NormalizeAngle(double a)
        {
            a = a % Math.PI;
            if (a < 0.0) a += Math.PI;
            if (a >= Math.PI) a -= Math.PI;
            return a;
        }

        private static bool IsParallel(double a1, double a2)
        {
            double diff = Math.Abs(a1 - a2);
            if (diff > Math.PI * 0.5) diff = Math.PI - diff;
            return diff < ParallelAngleTol;
        }

        private static bool SameExtDir(Vector2d u1, Vector2d u2)
        {
            return (u1.X * u2.X + u1.Y * u2.Y) > SameDirDotMin;
        }

        private static bool PtsNear(Point2d a, Point2d b)
        {
            double dx = a.X - b.X;
            double dy = a.Y - b.Y;
            return (dx * dx + dy * dy) <= (AnchorTolerance * AnchorTolerance);
        }

        private static bool TryGetSharedAnchor(DimRecord r1, DimRecord r2, out Point2d shared)
        {
            if (PtsNear(r1.P13, r2.P13) || PtsNear(r1.P13, r2.P14))
            {
                shared = r1.P13;
                return true;
            }
            if (PtsNear(r1.P14, r2.P13) || PtsNear(r1.P14, r2.P14))
            {
                shared = r1.P14;
                return true;
            }
            shared = default(Point2d);
            return false;
        }

        // Signed distance along r.UnitExt from point q to r's dimension line.
        private static double OffsetFrom(DimRecord r, Point2d q)
        {
            return ((r.P10.X - q.X) * r.Normal.X + (r.P10.Y - q.Y) * r.Normal.Y) / r.DotUN;
        }

        // Oblique projection onto r1's pipe axis (invariant to anchor offsets along r1.UnitExt).
        private static bool TryProjectPipeRun(
            DimRecord r1,
            DimRecord r2,
            out double t1Min,
            out double t1Max,
            out double t2Min,
            out double t2Max)
        {
            t1Min = t1Max = t2Min = t2Max = 0.0;

            double nux = -r1.UnitExt.Y;
            double nuy = r1.UnitExt.X;
            double denomT = r1.Dir.X * nux + r1.Dir.Y * nuy;
            if (Math.Abs(denomT) < MinDotUN)
            {
                return false;
            }

            // Anchor offsets along r1.UnitExt relative to r1.P13 (captures valve/flange symbol clearance).
            double s14 = ((r1.P14.X - r1.P13.X) * r1.Normal.X + (r1.P14.Y - r1.P13.Y) * r1.Normal.Y) / r1.DotUN;
            double s23 = ((r2.P13.X - r1.P13.X) * r1.Normal.X + (r2.P13.Y - r1.P13.Y) * r1.Normal.Y) / r1.DotUN;
            double s24 = ((r2.P14.X - r1.P13.X) * r1.Normal.X + (r2.P14.Y - r1.P13.Y) * r1.Normal.Y) / r1.DotUN;

            double minS = Math.Min(Math.Min(0.0, s14), Math.Min(s23, s24));
            double maxS = Math.Max(Math.Max(0.0, s14), Math.Max(s23, s24));
            if (maxS - minS > SymbolClearanceTol)
            {
                return false;
            }

            double t13 = (r1.P13.X * nux + r1.P13.Y * nuy) / denomT;
            double t14 = (r1.P14.X * nux + r1.P14.Y * nuy) / denomT;
            double t23 = (r2.P13.X * nux + r2.P13.Y * nuy) / denomT;
            double t24 = (r2.P14.X * nux + r2.P14.Y * nuy) / denomT;

            t1Min = Math.Min(t13, t14);
            t1Max = Math.Max(t13, t14);
            t2Min = Math.Min(t23, t24);
            t2Max = Math.Max(t23, t24);
            return true;
        }

        private static bool TryGetCollinearAdjacentPoint(DimRecord r1, DimRecord r2, out Point2d adjPt)
        {
            adjPt = default(Point2d);
            if (!IsParallel(r1.Angle, r2.Angle)
                || !TryProjectPipeRun(r1, r2, out double t1Min, out double t1Max, out double t2Min, out double t2Max))
            {
                return false;
            }

            double overlap = Math.Min(t1Max, t2Max) - Math.Max(t1Min, t2Min);
            if (overlap > AnchorTolerance)
            {
                return false;
            }

            double gap = Math.Max(t1Min, t2Min) - Math.Min(t1Max, t2Max);
            if (gap > GasketGapTolerance)
            {
                return false;
            }

            // Use the midpoint of the closest anchor pair so tiny slope differences (<1 deg)
            // between adjacent segments never cause false offsets or multi-pass drift.
            Point2d[] a1 = { r1.P13, r1.P14 };
            Point2d[] a2 = { r2.P13, r2.P14 };
            double bestD2 = double.MaxValue;
            Point2d bestA = r1.P13, bestB = r2.P13;
            foreach (Point2d p in a1)
            {
                foreach (Point2d q in a2)
                {
                    double dx = p.X - q.X;
                    double dy = p.Y - q.Y;
                    double d2 = dx * dx + dy * dy;
                    if (d2 < bestD2)
                    {
                        bestD2 = d2;
                        bestA = p;
                        bestB = q;
                    }
                }
            }

            adjPt = new Point2d(0.5 * (bestA.X + bestB.X), 0.5 * (bestA.Y + bestB.Y));
            return true;
        }

        private static bool CollinearOverlap(DimRecord r1, DimRecord r2)
        {
            if (!TryProjectPipeRun(r1, r2, out double t1Min, out double t1Max, out double t2Min, out double t2Max))
            {
                return false;
            }

            double overlap = Math.Min(t1Max, t2Max) - Math.Max(t1Min, t2Min);
            return overlap > AnchorTolerance;
        }

        private static double GetMaxInnerOffset(int idx, List<DimRecord> recs)
        {
            DimRecord r1 = recs[idx];
            double maxInner = 0.0;
            for (int k = 0; k < recs.Count; k++)
            {
                if (idx == k) continue;
                DimRecord r2 = recs[k];
                if (IsParallel(r1.Angle, r2.Angle)
                    && SameExtDir(r1.UnitExt, r2.UnitExt)
                    && CollinearOverlap(r1, r2)
                    && OffsetFrom(r1, r2.P10) > MinDelta)
                {
                    double innerOff = Math.Max(OffsetFrom(r2, r2.P13), OffsetFrom(r2, r2.P14));
                    if (innerOff > maxInner)
                    {
                        maxInner = innerOff;
                    }
                }
            }
            return maxInner;
        }

        private static bool IsOutermost(int idx, List<DimRecord> recs)
        {
            DimRecord r1 = recs[idx];
            for (int k = 0; k < recs.Count; k++)
            {
                if (idx == k) continue;
                DimRecord r2 = recs[k];
                if (IsParallel(r1.Angle, r2.Angle)
                    && SameExtDir(r1.UnitExt, r2.UnitExt)
                    && CollinearOverlap(r1, r2)
                    && OffsetFrom(r2, r1.P10) > MinDelta)
                {
                    return false;
                }
            }
            return true;
        }
    }
}
