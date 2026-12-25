using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.ProcessPower.DataLinks;
using Autodesk.ProcessPower.DataObjects;
using Autodesk.ProcessPower.P3dProjectParts;
using Autodesk.ProcessPower.PlantInstance;

namespace Plant3dIsoDimAlign
{
    public static class IsoNamer
    {
        public const string IsoPrefix = "ISO-L-";
        private const double MaxStartPointMatchDistMm = 5000.0;
        private const double MaxStartPointXmlAgeMinutes = 5.0;
        private const double MaxCaptureAgeMinutes = 10.0;
        private const double SameBatchProtectSeconds = 30.0;

        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTime> RecentRenamedTargets =
            new System.Collections.Concurrent.ConcurrentDictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);

        private static string _lastResolvedLineNumber;
        private static DateTime _lastResolvedUtc;

        private static readonly Regex CopySuffixRegex =
            new Regex(@" \(\d+\)$", RegexOptions.Compiled);
        private static readonly Regex TrailingSheetRegex =
            new Regex(@"-(\d+)$", RegexOptions.Compiled);
        private static readonly Regex MultiDashRegex =
            new Regex(@"-{2,}", RegexOptions.Compiled);
        private static readonly Regex DigitsOnlyRegex =
            new Regex(@"^\d+$", RegexOptions.Compiled);
        private static readonly Regex AlphaCodeRegex =
            new Regex(@"^[A-Za-z]{1,5}$", RegexOptions.Compiled);

        private static readonly HashSet<string> DefaultCodes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "BD", "BR", "C", "CA", "CD", "CHD", "CMR", "CMS", "DB", "DF", "DL", "DMW",
            "DR", "DW", "EC", "EF", "ER", "EV", "FG", "FPF", "FW", "HMR", "HMS", "HS",
            "IA", "K", "KA", "KC", "KS", "LO", "LS", "MS", "N", "OWS", "P", "PG", "PO",
            "PW", "RF", "RV", "SL", "SSW", "SW", "TW", "UA", "UW", "V", "WW"
        };

        private static readonly HashSet<string> DefaultSpecs = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "AA", "AAA1", "AAB1", "AAC2", "AC", "ACQ", "AE", "AF", "AG", "AL", "AP", "AS",
            "AS1", "BA", "BA2", "BB", "BBK", "BL", "BPZ", "BS", "BSZ", "CA", "CB", "CE",
            "CL", "CR", "DB", "DL", "ER", "KA", "PFA", "RUB", "AD", "CBA1", "CS", "CSA",
            "CSZ", "DBZ", "DS", "EA", "KB"
        };

        private static readonly HashSet<string> DefaultInsulations = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "N", "NI", "PP", "IH", "ET"
        };

        private static HashSet<string> _codesCache;
        private static HashSet<string> _specsCache;
        private static HashSet<string> _insulationsCache;

        internal sealed class CapturedPart
        {
            public string LineNumber { get; set; }
            public string ShtNo { get; set; }
            public bool HasPos { get; set; }
            public double X { get; set; }
            public double Y { get; set; }
            public double Z { get; set; }
        }

        internal sealed class IsoCaptureContext
        {
            public DateTime CapturedUtc { get; set; }
            public List<CapturedPart> Parts { get; set; } = new List<CapturedPart>();
        }

        /// <summary>
        /// Sanitizes a line number or sheet number segment for safe Windows file naming.
        /// </summary>
        public static string SanitizeSegment(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return string.Empty;
            }

            string trimmed = value.Trim().Replace("\"", string.Empty);
            char[] invalid = Path.GetInvalidFileNameChars();
            var sb = new StringBuilder(trimmed.Length);
            foreach (char c in trimmed)
            {
                if (Array.IndexOf(invalid, c) >= 0)
                {
                    sb.Append('-');
                }
                else
                {
                    sb.Append(c);
                }
            }

            string collapsed = MultiDashRegex.Replace(sb.ToString(), "-");
            return collapsed.Trim('-').Trim();
        }

        /// <summary>
        /// Parses CODE and NUMBER from a Plant 3D line number using codes.txt / specs.txt / insulations.txt.
        /// Examples:
        ///   "001-CMS-5019-6\"-AA"     -> code="CMS", number="5019"
        ///   "024-IA-1025-AL-1/2\"-NI" -> code="IA",  number="1025"
        ///   "C-25300-BBK-2\"-ET"      -> code="C",   number="25300"
        /// </summary>
        public static bool TryParseCodeAndNumber(string lineNumber, out string code, out string number)
        {
            code = null;
            number = null;
            if (string.IsNullOrWhiteSpace(lineNumber))
            {
                return false;
            }

            string raw = lineNumber.Trim();
            if (raw.StartsWith(IsoPrefix, StringComparison.OrdinalIgnoreCase))
            {
                raw = raw.Substring(IsoPrefix.Length);
            }

            string[] tokens = raw
                .Split(new[] { '-' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(t => t.Trim())
                .Where(t => t.Length > 0)
                .ToArray();

            if (tokens.Length < 2)
            {
                return false;
            }

            HashSet<string> codes = GetCodes();
            HashSet<string> specs = GetSpecs();
            HashSet<string> insulations = GetInsulations();

            // Pass 1: exact match against codes.txt followed by a pure numeric token.
            for (int i = 0; i < tokens.Length - 1; i++)
            {
                if (codes.Contains(tokens[i]) && DigitsOnlyRegex.IsMatch(tokens[i + 1]))
                {
                    code = tokens[i].ToUpperInvariant();
                    number = tokens[i + 1];
                    return true;
                }
            }

            // Pass 2: fallback for any new service code not yet listed in codes.txt
            // (alpha token not in specs/insulations, followed by a pure numeric token).
            for (int i = 0; i < tokens.Length - 1; i++)
            {
                if (AlphaCodeRegex.IsMatch(tokens[i])
                    && !specs.Contains(tokens[i])
                    && !insulations.Contains(tokens[i])
                    && DigitsOnlyRegex.IsMatch(tokens[i + 1]))
                {
                    code = tokens[i].ToUpperInvariant();
                    number = tokens[i + 1];
                    return true;
                }
            }

            return false;
        }

        private static HashSet<string> GetCodes()
        {
            if (_codesCache == null) _codesCache = LoadTokenList("codes.txt", DefaultCodes);
            return _codesCache;
        }

        private static HashSet<string> GetSpecs()
        {
            if (_specsCache == null) _specsCache = LoadTokenList("specs.txt", DefaultSpecs);
            return _specsCache;
        }

        private static HashSet<string> GetInsulations()
        {
            if (_insulationsCache == null) _insulationsCache = LoadTokenList("insulations.txt", DefaultInsulations);
            return _insulationsCache;
        }

        private static HashSet<string> LoadTokenList(string fileName, HashSet<string> defaults)
        {
            var set = new HashSet<string>(defaults, StringComparer.OrdinalIgnoreCase);
            string dllDir = Path.GetDirectoryName(typeof(IsoNamer).Assembly.Location) ?? string.Empty;
            string[] candidates =
            {
                Path.Combine(dllDir, fileName),
                Path.Combine(@"D:\VS\ISO\DATA", fileName)
            };

            foreach (string path in candidates)
            {
                if (!File.Exists(path)) continue;
                try
                {
                    foreach (string line in File.ReadAllLines(path))
                    {
                        string t = line.Trim();
                        if (t.Length > 0) set.Add(t);
                    }
                }
                catch
                {
                    // Fall back to embedded defaults.
                }
            }
            return set;
        }

        /// <summary>
        /// Builds the target filename stem in the format ISO-L-&lt;CODE&gt;-&lt;NUMBER&gt;-&lt;SHT_NO&gt;.
        /// </summary>
        public static string BuildTargetStem(string lineNumber, string shtNo)
        {
            string baseCore;
            if (TryParseCodeAndNumber(lineNumber, out string code, out string number))
            {
                baseCore = $"{code}-{number}";
            }
            else
            {
                string cleanLine = SanitizeSegment(lineNumber);
                if (string.IsNullOrEmpty(cleanLine))
                {
                    return null;
                }
                baseCore = cleanLine.StartsWith(IsoPrefix, StringComparison.OrdinalIgnoreCase)
                    ? cleanLine.Substring(IsoPrefix.Length)
                    : cleanLine;
            }

            string prefixedLine = IsoPrefix + baseCore;
            string cleanSht = SanitizeSegment(shtNo);
            return string.IsNullOrEmpty(cleanSht)
                ? prefixedLine
                : $"{prefixedLine}-{cleanSht}";
        }

        /// <summary>
        /// Strips Plant 3D duplicate copy suffixes like " (12)" and extracts any trailing "-N" sheet index.
        /// </summary>
        public static bool TryExtractCopyStrippedStem(string fileNameWithoutExt, out string baseStem, out int? sheetIndex)
        {
            baseStem = null;
            sheetIndex = null;
            if (string.IsNullOrWhiteSpace(fileNameWithoutExt))
            {
                return false;
            }

            baseStem = CopySuffixRegex.Replace(fileNameWithoutExt.Trim(), string.Empty);
            Match m = TrailingSheetRegex.Match(baseStem);
            if (m.Success && int.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int idx))
            {
                sheetIndex = idx;
            }

            return !string.IsNullOrEmpty(baseStem);
        }

        /// <summary>
        /// Reads the 3D start point coordinates from the companion *-StartPoint.xml file if fresh.
        /// </summary>
        public static bool TryReadStartPoint(string dwgPath, out double x, out double y, out double z)
        {
            x = y = z = 0.0;
            if (string.IsNullOrWhiteSpace(dwgPath) || !File.Exists(dwgPath))
            {
                return false;
            }

            string stem = Path.GetFileNameWithoutExtension(dwgPath);
            if (!TryExtractCopyStrippedStem(stem, out string baseStem, out _))
            {
                return false;
            }

            string dir = Path.GetDirectoryName(dwgPath);
            if (string.IsNullOrEmpty(dir))
            {
                return false;
            }

            string xmlPath = Path.Combine(dir, baseStem + "-StartPoint.xml");
            if (!File.Exists(xmlPath))
            {
                // Plant 3D Quick Iso only writes <prefix>-1-StartPoint.xml even when splitting
                // into multiple sheets (<prefix>-2.dwg, <prefix>-3.dwg, ...). Fall back to -1.
                Match m = TrailingSheetRegex.Match(baseStem);
                if (m.Success)
                {
                    string sibling1 = baseStem.Substring(0, m.Index) + "-1-StartPoint.xml";
                    string siblingPath = Path.Combine(dir, sibling1);
                    if (File.Exists(siblingPath))
                    {
                        xmlPath = siblingPath;
                    }
                }
            }
            if (!File.Exists(xmlPath))
            {
                return false;
            }

            double ageMinutes = Math.Abs((File.GetLastWriteTimeUtc(xmlPath) - File.GetLastWriteTimeUtc(dwgPath)).TotalMinutes);
            if (ageMinutes > MaxStartPointXmlAgeMinutes)
            {
                return false;
            }

            try
            {
                var doc = new XmlDocument();
                doc.Load(xmlPath);
                XmlNode sp = doc.SelectSingleNode("//StartPoint");
                if (sp?.Attributes == null)
                {
                    return false;
                }

                return TryParseDouble(sp.Attributes["X"]?.Value, out x)
                    && TryParseDouble(sp.Attributes["Y"]?.Value, out y)
                    && TryParseDouble(sp.Attributes["Z"]?.Value, out z);
            }
            catch
            {
                return false;
            }
        }

        internal static IsoCaptureContext CaptureFromObjectIds(Document doc, IEnumerable<ObjectId> ids)
        {
            var ctx = new IsoCaptureContext { CapturedUtc = DateTime.UtcNow };
            if (doc == null || ids == null)
            {
                return ctx;
            }

            try
            {
                CaptureFromObjectIdsCore(ids, ctx.Parts);
            }
            catch
            {
                // Ignore if Plant 3D project/assemblies are unavailable in current host.
            }

            return ctx;
        }

        internal static bool TryFindNearestPartInActiveDoc(
            Document doc,
            double x,
            double y,
            double z,
            out string lineNumber,
            out string shtNo)
        {
            lineNumber = null;
            shtNo = null;
            if (doc == null)
            {
                return false;
            }

            try
            {
                return FindNearestPartCore(doc.Database, x, y, z, out lineNumber, out shtNo);
            }
            catch
            {
                return false;
            }
        }

        internal static bool TryRenameIsoDwg(
            string dwgPath,
            IsoCaptureContext capture,
            Document activeDoc,
            Action<string> markProcessed,
            out string finalPath,
            out string reason)
        {
            finalPath = null;
            reason = null;

            if (string.IsNullOrWhiteSpace(dwgPath) || !File.Exists(dwgPath))
            {
                return false;
            }

            string fileName = Path.GetFileName(dwgPath);
            if (string.Equals(fileName, "TEMPLATE.dwg", StringComparison.OrdinalIgnoreCase)
                || fileName.StartsWith(IsoPrefix, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            string stemNoExt = Path.GetFileNameWithoutExtension(dwgPath);
            TryExtractCopyStrippedStem(stemNoExt, out string baseStem, out int? sheetIndex);

            bool isUserDefined = fileName.StartsWith("UserDefinedLine", StringComparison.OrdinalIgnoreCase);
            bool hasStartPoint = TryReadStartPoint(dwgPath, out double sx, out double sy, out double sz);
            if (!isUserDefined && !hasStartPoint)
            {
                return false;
            }

            string lineNumber = null;
            string shtNo = null;

            bool hasFreshCapture = capture != null
                && (DateTime.UtcNow - capture.CapturedUtc).TotalMinutes <= MaxCaptureAgeMinutes
                && capture.Parts.Count > 0;

            if (hasFreshCapture)
            {
                ResolveFromCapture(capture, hasStartPoint, sx, sy, sz, sheetIndex, out lineNumber, out shtNo);
            }
            else if (hasStartPoint && activeDoc != null)
            {
                TryFindNearestPartInActiveDoc(activeDoc, sx, sy, sz, out lineNumber, out shtNo);
            }

            // Override SHT_NO from the exact matching PIPELINE-REFERENCE section in the latest PCF
            // (ignoring CONTINUATION components), because Plant 3D may number UserDefinedLine-1/-2
            // in any order and only writes a single StartPoint.xml.
            if (!string.IsNullOrEmpty(baseStem) && TryResolveShtNoFromPcf(baseStem, out string pcfShtNo))
            {
                shtNo = pcfShtNo;
            }

            if (string.IsNullOrWhiteSpace(lineNumber)
                && !string.IsNullOrWhiteSpace(_lastResolvedLineNumber)
                && (DateTime.UtcNow - _lastResolvedUtc).TotalSeconds <= 60.0)
            {
                lineNumber = _lastResolvedLineNumber;
            }

            if (string.IsNullOrWhiteSpace(lineNumber))
            {
                reason = "Could not resolve LineNumber from Quick Iso selection or active model.";
                return false;
            }

            _lastResolvedLineNumber = lineNumber;
            _lastResolvedUtc = DateTime.UtcNow;

            string dir = Path.GetDirectoryName(dwgPath);
            string targetPath = ResolveTargetPath(dir, dwgPath, lineNumber, shtNo, sheetIndex);
            if (string.IsNullOrEmpty(targetPath)
                || string.Equals(dwgPath, targetPath, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            markProcessed?.Invoke(dwgPath);
            markProcessed?.Invoke(targetPath);
            RecentRenamedTargets[targetPath] = DateTime.UtcNow;
            File.Move(dwgPath, targetPath);
            finalPath = targetPath;
            return true;
        }

        private static void ResolveFromCapture(
            IsoCaptureContext capture,
            bool hasStartPoint,
            double sx,
            double sy,
            double sz,
            int? sheetIndex,
            out string lineNumber,
            out string shtNo)
        {
            lineNumber = null;
            shtNo = null;

            if (hasStartPoint)
            {
                CapturedPart nearest = null;
                double bestDist2 = double.MaxValue;
                foreach (CapturedPart p in capture.Parts)
                {
                    if (!p.HasPos) continue;
                    double dx = p.X - sx;
                    double dy = p.Y - sy;
                    double dz = p.Z - sz;
                    double dist2 = dx * dx + dy * dy + dz * dz;
                    if (dist2 < bestDist2)
                    {
                        bestDist2 = dist2;
                        nearest = p;
                    }
                }

                if (nearest != null)
                {
                    lineNumber = nearest.LineNumber;
                    shtNo = nearest.ShtNo;
                    return;
                }
            }

            var groups = capture.Parts
                .GroupBy(p => new
                {
                    Line = p.LineNumber ?? string.Empty,
                    Sht = p.ShtNo ?? string.Empty
                })
                .Select(g => new
                {
                    g.Key.Line,
                    g.Key.Sht,
                    Count = g.Count()
                })
                .ToList();

            if (groups.Count == 0)
            {
                return;
            }

            if (sheetIndex.HasValue && groups.Count > 1)
            {
                var ordered = groups
                    .OrderBy(g => g.Line, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(g => int.TryParse(g.Sht, NumberStyles.Integer, CultureInfo.InvariantCulture, out int n) ? n : int.MaxValue)
                    .ThenBy(g => g.Sht, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                int idx = sheetIndex.Value - 1;
                if (idx >= 0 && idx < ordered.Count)
                {
                    lineNumber = ordered[idx].Line;
                    shtNo = ordered[idx].Sht;
                    return;
                }
            }

            var dominant = groups.OrderByDescending(g => g.Count).First();
            lineNumber = dominant.Line;
            shtNo = dominant.Sht;
        }

        /// <summary>
        /// Reads the exact non-continuation BOMCOLUMN_SHT/NO value for a given PIPELINE-REFERENCE
        /// (e.g. "UserDefinedLine-1", "UserDefinedLine-2") from the most recent PCF file.
        /// </summary>
        public static bool TryResolveShtNoFromPcf(string pipelineRef, out string shtNo)
        {
            shtNo = null;
            if (string.IsNullOrWhiteSpace(pipelineRef)) return false;

            foreach (FileInfo fi in GetRecentPcfFiles())
            {
                try
                {
                    if (TryExtractShtNoFromPcfFile(fi.FullName, pipelineRef, out shtNo))
                    {
                        return true;
                    }
                }
                catch
                {
                    // Ignore locked/unreadable PCF.
                }
            }

            return false;
        }

        /// <summary>
        /// Finds the SHT_NO of a CONTINUATION component in the latest PCF whose END-POINT or CO-ORDS
        /// is near (x, y, z). Used to resolve CONT. ON sheet numbers accurately.
        /// </summary>
        public static bool TryResolveContinuationShtNoFromPcf(
            double x,
            double y,
            double z,
            string excludeShtNo,
            out string shtNo)
        {
            shtNo = null;
            foreach (FileInfo fi in GetRecentPcfFiles())
            {
                try
                {
                    if (TryExtractContinuationShtNoFromPcfFile(fi.FullName, x, y, z, excludeShtNo, out shtNo))
                    {
                        return true;
                    }
                }
                catch
                {
                    // Ignore locked/unreadable PCF.
                }
            }
            return false;
        }

        private static List<FileInfo> GetRecentPcfFiles()
        {
            var dirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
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
            }
            catch
            {
                // Ignore if Plant 3D host is unavailable.
            }

            const string fallbackPcfDir = @"D:\PLANT3D\MK\MK\Isometric\Vican-BORDER\PCFs";
            if (Directory.Exists(fallbackPcfDir)) dirs.Add(fallbackPcfDir);

            var files = new List<FileInfo>();
            foreach (string dir in dirs)
            {
                try { files.AddRange(new DirectoryInfo(dir).GetFiles("*.pcf")); }
                catch { }
            }

            return files.OrderByDescending(f => f.LastWriteTimeUtc).Take(5).ToList();
        }

        private static bool TryExtractContinuationShtNoFromPcfFile(
            string pcfPath,
            double x,
            double y,
            double z,
            string excludeShtNo,
            out string shtNo)
        {
            shtNo = null;
            string[] lines = File.ReadAllLines(pcfPath);

            string bestDiffSht = null;
            double bestDiffDist2 = 50.0 * 50.0;
            string bestAnySht = null;
            double bestAnyDist2 = 50.0 * 50.0;

            bool inComponent = false;
            bool isContinuation = false;
            string compShtNo = null;
            double minCompDist2 = double.MaxValue;

            Action flush = () =>
            {
                if (inComponent && isContinuation && !string.IsNullOrEmpty(compShtNo) && minCompDist2 < 50.0 * 50.0)
                {
                    if (minCompDist2 < bestAnyDist2)
                    {
                        bestAnyDist2 = minCompDist2;
                        bestAnySht = compShtNo;
                    }
                    if (!string.Equals(compShtNo, excludeShtNo, StringComparison.OrdinalIgnoreCase)
                        && minCompDist2 < bestDiffDist2)
                    {
                        bestDiffDist2 = minCompDist2;
                        bestDiffSht = compShtNo;
                    }
                }
                inComponent = false;
                isContinuation = false;
                compShtNo = null;
                minCompDist2 = double.MaxValue;
            };

            foreach (string rawLine in lines)
            {
                if (rawLine.Length > 0 && !char.IsWhiteSpace(rawLine[0]))
                {
                    flush();
                    string trimmed = rawLine.Trim();
                    if (!trimmed.StartsWith("PIPELINE-REFERENCE", StringComparison.OrdinalIgnoreCase)
                        && !trimmed.StartsWith("ISOGEN-FILES", StringComparison.OrdinalIgnoreCase)
                        && !trimmed.StartsWith("UNITS-", StringComparison.OrdinalIgnoreCase)
                        && !trimmed.StartsWith("MATERIALS", StringComparison.OrdinalIgnoreCase)
                        && !trimmed.StartsWith("ITEM-CODE", StringComparison.OrdinalIgnoreCase))
                    {
                        inComponent = true;
                    }
                    continue;
                }

                if (!inComponent) continue;
                string t = rawLine.Trim();
                if (string.Equals(t, "CONTINUATION", StringComparison.OrdinalIgnoreCase))
                {
                    isContinuation = true;
                }
                else if (t.StartsWith("END-POINT", StringComparison.OrdinalIgnoreCase)
                    || t.StartsWith("CO-ORDS", StringComparison.OrdinalIgnoreCase))
                {
                    string[] parts = t.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length >= 4
                        && TryParseDouble(parts[1], out double px)
                        && TryParseDouble(parts[2], out double py)
                        && TryParseDouble(parts[3], out double pz))
                    {
                        double dx = px - x;
                        double dy = py - y;
                        double dz = pz - z;
                        double d2 = dx * dx + dy * dy + dz * dz;
                        if (d2 < minCompDist2) minCompDist2 = d2;
                    }
                }
                else
                {
                    int idx = t.IndexOf("BOMCOLUMN_SHT/NO_", StringComparison.OrdinalIgnoreCase);
                    if (idx >= 0)
                    {
                        string val = t.Substring(idx + "BOMCOLUMN_SHT/NO_".Length).Trim();
                        if (!string.IsNullOrEmpty(val)) compShtNo = val;
                    }
                }
            }
            flush();

            shtNo = !string.IsNullOrEmpty(bestDiffSht) ? bestDiffSht : bestAnySht;
            return !string.IsNullOrEmpty(shtNo);
        }

        internal static bool TryFindContinuationShtNoInActiveDoc(
            Document doc,
            double x,
            double y,
            double z,
            string targetCode,
            string targetNumber,
            string excludeShtNo,
            out string shtNo)
        {
            shtNo = null;
            if (doc == null) return false;
            try
            {
                return FindContinuationShtNoCore(doc.Database, x, y, z, targetCode, targetNumber, excludeShtNo, out shtNo);
            }
            catch
            {
                return false;
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool FindContinuationShtNoCore(
            Database db,
            double x,
            double y,
            double z,
            string targetCode,
            string targetNumber,
            string excludeShtNo,
            out string shtNo)
        {
            shtNo = null;
            var proj = PlantApplication.CurrentProject;
            if (proj == null) return false;
            var piping = proj.ProjectParts["Piping"] as PipingProject;
            DataLinksManager dlm = piping?.DataLinksManager;
            if (dlm == null) return false;

            string bestDiffSht = null;
            double bestDiffDist2 = MaxStartPointMatchDistMm * MaxStartPointMatchDistMm;
            string bestAnySht = null;
            double bestAnyDist2 = MaxStartPointMatchDistMm * MaxStartPointMatchDistMm;

            using (Transaction tr = db.TransactionManager.StartTransaction())
            {
                var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
                var ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForRead);
                foreach (ObjectId id in ms)
                {
                    int rowId = dlm.FindAcPpRowId(id);
                    if (rowId < 0) continue;
                    if (!TryReadRowMetadata(dlm, rowId, out CapturedPart part) || !part.HasPos) continue;
                    if (string.IsNullOrWhiteSpace(part.ShtNo)) continue;

                    if (!string.IsNullOrEmpty(targetCode) && !string.IsNullOrEmpty(targetNumber))
                    {
                        if (!TryParseCodeAndNumber(part.LineNumber, out string pc, out string pn)
                            || !string.Equals(pc, targetCode, StringComparison.OrdinalIgnoreCase)
                            || !string.Equals(pn, targetNumber, StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }
                    }

                    double dx = part.X - x;
                    double dy = part.Y - y;
                    double dz = part.Z - z;
                    double d2 = dx * dx + dy * dy + dz * dz;
                    if (d2 < bestAnyDist2)
                    {
                        bestAnyDist2 = d2;
                        bestAnySht = part.ShtNo;
                    }
                    if (!string.Equals(part.ShtNo, excludeShtNo, StringComparison.OrdinalIgnoreCase)
                        && d2 < bestDiffDist2)
                    {
                        bestDiffDist2 = d2;
                        bestDiffSht = part.ShtNo;
                    }
                }
            }

            shtNo = !string.IsNullOrEmpty(bestDiffSht) ? bestDiffSht : bestAnySht;
            return !string.IsNullOrEmpty(shtNo);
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

        private static bool TryExtractShtNoFromPcfFile(string pcfPath, string pipelineRef, out string shtNo)
        {
            shtNo = null;
            string[] lines = File.ReadAllLines(pcfPath);
            var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            bool inTargetPipeline = false;
            bool inComponent = false;
            bool isContinuation = false;
            string compShtNo = null;

            Action flushComponent = () =>
            {
                if (inTargetPipeline && inComponent && !isContinuation && !string.IsNullOrEmpty(compShtNo))
                {
                    counts.TryGetValue(compShtNo, out int c);
                    counts[compShtNo] = c + 1;
                }
                inComponent = false;
                isContinuation = false;
                compShtNo = null;
            };

            foreach (string rawLine in lines)
            {
                if (rawLine.Length > 0 && !char.IsWhiteSpace(rawLine[0]))
                {
                    flushComponent();
                    string trimmed = rawLine.Trim();
                    if (trimmed.StartsWith("PIPELINE-REFERENCE", StringComparison.OrdinalIgnoreCase))
                    {
                        string refName = trimmed.Substring("PIPELINE-REFERENCE".Length).Trim();
                        inTargetPipeline = string.Equals(refName, pipelineRef, StringComparison.OrdinalIgnoreCase);
                    }
                    else if (trimmed.Equals("MATERIALS", StringComparison.OrdinalIgnoreCase))
                    {
                        inTargetPipeline = false;
                    }
                    else if (inTargetPipeline)
                    {
                        inComponent = true;
                    }
                }
                else if (inTargetPipeline && inComponent)
                {
                    string trimmed = rawLine.Trim();
                    if (trimmed.Equals("CONTINUATION", StringComparison.OrdinalIgnoreCase))
                    {
                        isContinuation = true;
                    }
                    else
                    {
                        int idx = trimmed.IndexOf("BOMCOLUMN_SHT/NO_", StringComparison.OrdinalIgnoreCase);
                        if (idx >= 0)
                        {
                            string val = trimmed.Substring(idx + "BOMCOLUMN_SHT/NO_".Length).Trim();
                            if (val.Length > 0) compShtNo = val;
                        }
                    }
                }
            }

            flushComponent();

            if (counts.Count == 0) return false;
            shtNo = counts.OrderByDescending(kv => kv.Value).First().Key;
            return true;
        }

        private static string ResolveTargetPath(
            string dir,
            string dwgPath,
            string lineNumber,
            string shtNo,
            int? sheetIndex)
        {
            string cleanSht = SanitizeSegment(shtNo);
            bool hasExplicitShtNo = !string.IsNullOrEmpty(cleanSht);

            if (hasExplicitShtNo)
            {
                string stem = BuildTargetStem(lineNumber, cleanSht);
                if (string.IsNullOrEmpty(stem)) return null;

                string primary = Path.Combine(dir, stem + ".dwg");
                if (string.Equals(dwgPath, primary, StringComparison.OrdinalIgnoreCase))
                {
                    return primary;
                }

                if (File.Exists(primary))
                {
                    bool writtenThisBatch =
                        (RecentRenamedTargets.TryGetValue(primary, out DateTime renamedAt)
                         && (DateTime.UtcNow - renamedAt).TotalSeconds <= SameBatchProtectSeconds)
                        || (DateTime.UtcNow - File.GetLastWriteTimeUtc(primary)).TotalSeconds <= SameBatchProtectSeconds;

                    if (!writtenThisBatch)
                    {
                        try
                        {
                            File.Delete(primary);
                            return primary;
                        }
                        catch
                        {
                            // Fall through to unique numbered copy if file is locked.
                        }
                    }

                    for (int copy = 2; copy < 1000; copy++)
                    {
                        string alt = Path.Combine(dir, $"{stem} ({copy}).dwg");
                        if (!File.Exists(alt)) return alt;
                    }
                }

                return primary;
            }

            int n = sheetIndex.HasValue && sheetIndex.Value >= 1 ? sheetIndex.Value : 1;
            for (; n < 10000; n++)
            {
                string stem = BuildTargetStem(lineNumber, n.ToString(CultureInfo.InvariantCulture));
                if (string.IsNullOrEmpty(stem)) return null;

                string candidate = Path.Combine(dir, stem + ".dwg");
                if (!File.Exists(candidate) || string.Equals(dwgPath, candidate, StringComparison.OrdinalIgnoreCase))
                {
                    return candidate;
                }
            }

            return null;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static DataLinksManager GetPipingDataLinksManager()
        {
            var proj = PlantApplication.CurrentProject;
            if (proj == null) return null;

            var piping = proj.ProjectParts["Piping"] as PipingProject;
            return piping?.DataLinksManager;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void CaptureFromObjectIdsCore(IEnumerable<ObjectId> ids, List<CapturedPart> parts)
        {
            DataLinksManager dlm = GetPipingDataLinksManager();
            if (dlm == null) return;

            var seenRows = new HashSet<int>();
            foreach (ObjectId oid in ids)
            {
                if (oid.IsNull || oid.IsErased) continue;

                int rowId = dlm.FindAcPpRowId(oid);
                if (rowId <= 0 || !seenRows.Add(rowId)) continue;

                if (TryReadRowMetadata(dlm, rowId, out CapturedPart part))
                {
                    parts.Add(part);
                }
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool FindNearestPartCore(
            Database db,
            double x,
            double y,
            double z,
            out string lineNumber,
            out string shtNo)
        {
            lineNumber = null;
            shtNo = null;
            if (db == null) return false;

            DataLinksManager dlm = GetPipingDataLinksManager();
            if (dlm == null) return false;

            PnPRowIdArray rowIds = dlm.SelectAcPpRowIds(db, "PipeRunComponent");
            if (rowIds == null || rowIds.Count == 0)
            {
                rowIds?.Dispose();
                rowIds = dlm.SelectAcPpRowIds(db);
            }
            if (rowIds == null) return false;

            double maxDist2 = MaxStartPointMatchDistMm * MaxStartPointMatchDistMm;
            double bestDist2 = maxDist2;
            CapturedPart best = null;

            using (rowIds)
            {
                for (var node = rowIds.First; node != null; node = node.Next)
                {
                    if (!TryReadRowMetadata(dlm, node.Value, out CapturedPart part) || !part.HasPos)
                    {
                        continue;
                    }

                    double dx = part.X - x;
                    double dy = part.Y - y;
                    double dz = part.Z - z;
                    double dist2 = dx * dx + dy * dy + dz * dz;
                    if (dist2 <= bestDist2)
                    {
                        bestDist2 = dist2;
                        best = part;
                    }
                }
            }

            if (best == null) return false;
            lineNumber = best.LineNumber;
            shtNo = best.ShtNo;
            return true;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool TryReadRowMetadata(DataLinksManager dlm, int rowId, out CapturedPart part)
        {
            part = null;
            List<KeyValuePair<string, string>> props = dlm.GetAllProperties(rowId, true);
            if (props == null || props.Count == 0)
            {
                return false;
            }

            string lineNumber = FindProp(props, "LineNumberTag");
            string shtNo = FindProp(props, "SHT_NO");

            if (string.IsNullOrWhiteSpace(lineNumber) || lineNumber.Trim() == "?")
            {
                using (PnPRowIdArray lgIds = dlm.GetRelatedRowIds("P3dLineGroupPartRelationship", "Part", rowId, "LineGroup"))
                {
                    if (lgIds != null && lgIds.Count > 0 && lgIds.First != null)
                    {
                        List<KeyValuePair<string, string>> lgProps = dlm.GetAllProperties(lgIds.First.Value, true);
                        if (lgProps != null)
                        {
                            string tag = FindProp(lgProps, "Tag");
                            if (string.IsNullOrWhiteSpace(tag))
                            {
                                tag = FindProp(lgProps, "Number");
                            }
                            if (!string.IsNullOrWhiteSpace(tag))
                            {
                                lineNumber = tag;
                            }
                        }
                    }
                }
            }

            if (string.IsNullOrWhiteSpace(lineNumber) || lineNumber.Trim() == "?")
            {
                return false;
            }

            double px = 0.0, py = 0.0, pz = 0.0;
            bool hasPos = (TryParseDouble(FindProp(props, "Position X"), out px)
                           && TryParseDouble(FindProp(props, "Position Y"), out py)
                           && TryParseDouble(FindProp(props, "Position Z"), out pz))
                          || (TryParseDouble(FindProp(props, "COG X"), out px)
                              && TryParseDouble(FindProp(props, "COG Y"), out py)
                              && TryParseDouble(FindProp(props, "COG Z"), out pz));

            part = new CapturedPart
            {
                LineNumber = lineNumber.Trim(),
                ShtNo = shtNo?.Trim(),
                HasPos = hasPos,
                X = px,
                Y = py,
                Z = pz
            };
            return true;
        }

        private static string FindProp(List<KeyValuePair<string, string>> props, string key)
        {
            foreach (KeyValuePair<string, string> kv in props)
            {
                if (string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase))
                {
                    return kv.Value;
                }
            }
            return null;
        }

        private static bool TryParseDouble(string s, out double val)
        {
            val = 0.0;
            if (string.IsNullOrWhiteSpace(s)) return false;
            return double.TryParse(s.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out val);
        }
    }
}
