using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace CivilBim.Core;

public sealed class NgiSheet
{
    public string SourcePath { get; init; } = "";
    public string Projection { get; init; } = "";
    public Dictionary<string, ShapeDataset> Layers { get; init; } = new(StringComparer.OrdinalIgnoreCase);
}

public static class NgiDataset
{
    public static readonly HashSet<string> DefaultSiteLayers = new(StringComparer.OrdinalIgnoreCase)
    {
        "F0010000", "F0020000", "A0010000", "B0010000"
    };

    public static NgiSheet Load(string ngiPath, IReadOnlySet<string>? targetLayers = null)
    {
        if (!File.Exists(ngiPath)) throw new InvalidDataException($"NGI 파일을 찾을 수 없습니다: {ngiPath}");
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

        var ndaPath = Path.ChangeExtension(ngiPath, ".nda");
        var ndaAttributes = File.Exists(ndaPath) ? ReadNda(ndaPath, targetLayers) : new Dictionary<string, Dictionary<int, Dictionary<string, string>>>(StringComparer.OrdinalIgnoreCase);
        var rawLayers = ReadNgi(ngiPath, targetLayers);

        var allPoints = rawLayers.Values.SelectMany(list => list).SelectMany(f => f.Parts).SelectMany(p => p).ToList();
        var projection = ResolveProjection(ngiPath, allPoints);

        var datasets = new Dictionary<string, ShapeDataset>(StringComparer.OrdinalIgnoreCase);
        foreach (var (layerName, features) in rawLayers)
        {
            ndaAttributes.TryGetValue(layerName, out var layerAttrs);
            var joined = new List<ShapeFeature>(features.Count);
            foreach (var f in features)
            {
                var attrs = layerAttrs != null && layerAttrs.TryGetValue(f.Number, out var row)
                    ? row
                    : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                joined.Add(f with { Attributes = attrs });
            }
            datasets[layerName] = new ShapeDataset { Projection = projection, Features = joined };
        }

        return new NgiSheet { SourcePath = ngiPath, Projection = projection, Layers = datasets };
    }

    private static string[] ReadLinesAutoEncoding(string path)
    {
        var bytes = File.ReadAllBytes(path);
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            return SplitLines(Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3));
        try
        {
            var utf8Strict = new UTF8Encoding(false, true);
            return SplitLines(utf8Strict.GetString(bytes));
        }
        catch (DecoderFallbackException)
        {
            return SplitLines(Encoding.GetEncoding(949).GetString(bytes));
        }
    }

    private static string[] SplitLines(string text) => text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');

    private static Dictionary<string, List<ShapeFeature>> ReadNgi(string path, IReadOnlySet<string>? targetLayers)
    {
        var lines = ReadLinesAutoEncoding(path);
        var layers = new Dictionary<string, List<ShapeFeature>>(StringComparer.OrdinalIgnoreCase);
        var i = 0;

        while (i < lines.Length)
        {
            var line = lines[i++].Trim();
            if (!line.Equals("<LAYER_START>", StringComparison.OrdinalIgnoreCase)) continue;

            var layerName = "";
            var dim = 2;
            var inData = false;
            var skipLayer = false;
            List<ShapeFeature>? currentList = null;

            while (i < lines.Length)
            {
                var cur = lines[i++].Trim();
                if (cur.Equals("<LAYER_END>", StringComparison.OrdinalIgnoreCase)) break;
                if (skipLayer) continue;

                if (!inData)
                {
                    if (cur.Equals("$LAYER_NAME", StringComparison.OrdinalIgnoreCase))
                    {
                        while (i < lines.Length && string.IsNullOrWhiteSpace(lines[i])) i++;
                        if (i < lines.Length)
                        {
                            layerName = lines[i++].Trim().Trim('"').Trim();
                            if (targetLayers != null && !targetLayers.Contains(layerName))
                            {
                                skipLayer = true;
                            }
                            else
                            {
                                if (!layers.TryGetValue(layerName, out currentList))
                                {
                                    currentList = [];
                                    layers[layerName] = currentList;
                                }
                            }
                        }
                    }
                    else if (cur.StartsWith("DIM(", StringComparison.OrdinalIgnoreCase) && cur.EndsWith(')'))
                    {
                        if (int.TryParse(cur[4..^1].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedDim))
                            dim = parsedDim;
                    }
                    else if (cur.Equals("<DATA>", StringComparison.OrdinalIgnoreCase))
                    {
                        inData = true;
                    }
                    continue;
                }

                if (cur.Equals("<END>", StringComparison.OrdinalIgnoreCase))
                {
                    inData = false;
                    continue;
                }

                if (!cur.StartsWith("$RECORD", StringComparison.OrdinalIgnoreCase)) continue;
                var recPart = cur[7..].Trim();
                if (!int.TryParse(recPart, NumberStyles.Integer, CultureInfo.InvariantCulture, out var recordId)) continue;

                // Read geometry keyword
                while (i < lines.Length && string.IsNullOrWhiteSpace(lines[i])) i++;
                if (i >= lines.Length) break;
                var geomType = lines[i++].Trim().ToUpperInvariant();

                var parts = new List<List<Point3>>();
                int shapeType;

                if (geomType == "POINT")
                {
                    shapeType = dim >= 3 ? 11 : 1;
                    while (i < lines.Length && string.IsNullOrWhiteSpace(lines[i])) i++;
                    if (i < lines.Length && TryParsePoint(lines[i].Trim(), out var pt))
                    {
                        i++;
                        parts.Add([pt]);
                    }
                }
                else if (geomType == "MULTIPOINT")
                {
                    shapeType = dim >= 3 ? 18 : 8;
                    var pts = ReadVertexBlock(lines, ref i);
                    if (pts.Count > 0) parts.Add(pts);
                }
                else if (geomType == "LINESTRING")
                {
                    shapeType = dim >= 3 ? 13 : 3;
                    var pts = ReadVertexBlock(lines, ref i);
                    if (pts.Count > 0) parts.Add(pts);
                }
                else if (geomType is "MULTILINESTRING" or "POLYGON" or "MULTIPOLYGON")
                {
                    shapeType = geomType == "MULTILINESTRING" ? (dim >= 3 ? 13 : 3) : (dim >= 3 ? 15 : 5);
                    while (i < lines.Length && string.IsNullOrWhiteSpace(lines[i])) i++;
                    if (i < lines.Length)
                    {
                        var header = lines[i].Trim();
                        var numParts = 1;
                        if (header.StartsWith("NUMPARTS", StringComparison.OrdinalIgnoreCase))
                        {
                            var rest = header[8..].Trim();
                            if (!int.TryParse(rest, NumberStyles.Integer, CultureInfo.InvariantCulture, out numParts) || numParts < 0)
                                throw new InvalidDataException($"NGI NUMPARTS 형식 오류 ({Path.GetFileName(path)}, {layerName}, RECORD {recordId}): {header}");
                            i++;
                        }
                        for (var p = 0; p < numParts; p++)
                        {
                            var pts = ReadVertexBlock(lines, ref i);
                            if (pts.Count > 0) parts.Add(pts);
                        }
                    }
                }
                else
                {
                    continue;
                }

                if (parts.Count > 0 && currentList != null)
                {
                    foreach (var pt in parts.SelectMany(x => x)) Guard.Finite(pt.X, pt.Y, pt.Z);
                    currentList.Add(new ShapeFeature(recordId, shapeType, parts, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), false));
                }
            }
        }

        return layers;
    }

    private static List<Point3> ReadVertexBlock(string[] lines, ref int i)
    {
        while (i < lines.Length && string.IsNullOrWhiteSpace(lines[i])) i++;
        if (i >= lines.Length) return [];
        if (!int.TryParse(lines[i].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var count) || count < 0 || count > 2_000_000)
            return [];
        i++;
        var result = new List<Point3>(count);
        for (var k = 0; k < count && i < lines.Length; k++)
        {
            while (i < lines.Length && string.IsNullOrWhiteSpace(lines[i])) i++;
            if (i >= lines.Length) break;
            if (!TryParsePoint(lines[i].Trim(), out var pt)) break;
            i++;
            result.Add(pt);
        }
        return result;
    }

    private static bool TryParsePoint(string text, out Point3 point)
    {
        point = default;
        var tokens = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length < 2) return false;
        if (!double.TryParse(tokens[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var x)) return false;
        if (!double.TryParse(tokens[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var y)) return false;
        var z = 0.0;
        if (tokens.Length >= 3 && double.TryParse(tokens[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var parsedZ)) z = parsedZ;
        point = new Point3(x, y, z);
        return true;
    }

    private static Dictionary<string, Dictionary<int, Dictionary<string, string>>> ReadNda(string path, IReadOnlySet<string>? targetLayers)
    {
        var lines = ReadLinesAutoEncoding(path);
        var result = new Dictionary<string, Dictionary<int, Dictionary<string, string>>>(StringComparer.OrdinalIgnoreCase);
        var i = 0;

        while (i < lines.Length)
        {
            var line = lines[i++].Trim();
            if (!line.Equals("<LAYER_START>", StringComparison.OrdinalIgnoreCase)) continue;

            var layerName = "";
            var fields = new List<string>();
            var inFieldDef = false;
            var inData = false;
            var skipLayer = false;
            Dictionary<int, Dictionary<string, string>>? records = null;

            while (i < lines.Length)
            {
                var cur = lines[i++].Trim();
                if (cur.Equals("<LAYER_END>", StringComparison.OrdinalIgnoreCase)) break;
                if (skipLayer) continue;

                if (!inData)
                {
                    if (cur.Equals("$LAYER_NAME", StringComparison.OrdinalIgnoreCase))
                    {
                        while (i < lines.Length && string.IsNullOrWhiteSpace(lines[i])) i++;
                        if (i < lines.Length)
                        {
                            layerName = lines[i++].Trim().Trim('"').Trim();
                            if (targetLayers != null && !targetLayers.Contains(layerName))
                            {
                                skipLayer = true;
                            }
                            else
                            {
                                if (!result.TryGetValue(layerName, out records))
                                {
                                    records = new Dictionary<int, Dictionary<string, string>>();
                                    result[layerName] = records;
                                }
                            }
                        }
                    }
                    else if (cur.Equals("$ASPATIAL_FIELD_DEF", StringComparison.OrdinalIgnoreCase))
                    {
                        inFieldDef = true;
                    }
                    else if (inFieldDef && cur.Equals("$END", StringComparison.OrdinalIgnoreCase))
                    {
                        inFieldDef = false;
                    }
                    else if (inFieldDef)
                    {
                        var m = Regex.Match(cur, @"ATTRIB\s*\(\s*""([^""]+)""", RegexOptions.IgnoreCase);
                        if (m.Success) fields.Add(m.Groups[1].Value.Trim());
                    }
                    else if (cur.Equals("<DATA>", StringComparison.OrdinalIgnoreCase))
                    {
                        inData = true;
                    }
                    continue;
                }

                if (cur.Equals("<END>", StringComparison.OrdinalIgnoreCase))
                {
                    inData = false;
                    continue;
                }

                if (!cur.StartsWith("$RECORD", StringComparison.OrdinalIgnoreCase)) continue;
                var recPart = cur[7..].Trim();
                if (!int.TryParse(recPart, NumberStyles.Integer, CultureInfo.InvariantCulture, out var recordId)) continue;

                while (i < lines.Length && string.IsNullOrWhiteSpace(lines[i])) i++;
                if (i >= lines.Length) break;
                var valueLine = lines[i++].Trim();
                if (records == null) continue;

                var values = ParseNdaRow(valueLine);
                var row = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                for (var f = 0; f < fields.Count && f < values.Count; f++)
                    row[fields[f]] = values[f];
                records[recordId] = row;
            }
        }

        return result;
    }

    private static List<string> ParseNdaRow(string line)
    {
        var values = new List<string>();
        var sb = new StringBuilder();
        var inQuotes = false;
        var quoted = false;

        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (inQuotes)
            {
                if (c == '"')
                {
                    if (i + 1 < line.Length && line[i + 1] == '"') { sb.Append('"'); i++; }
                    else inQuotes = false;
                }
                else sb.Append(c);
            }
            else
            {
                if (c == '"') { inQuotes = true; quoted = true; }
                else if (c == ',')
                {
                    values.Add(FinalizeToken(sb.ToString(), quoted));
                    sb.Clear();
                    quoted = false;
                }
                else sb.Append(c);
            }
        }
        values.Add(FinalizeToken(sb.ToString(), quoted));
        return values;
    }

    private static string FinalizeToken(string raw, bool quoted)
    {
        var trimmed = raw.Trim();
        if (!quoted && trimmed.Equals("NULL", StringComparison.OrdinalIgnoreCase)) return "";
        return trimmed;
    }

    private static string ResolveProjection(string ngiPath, List<Point3> samplePoints)
    {
        var prj = Path.ChangeExtension(ngiPath, ".prj");
        if (File.Exists(prj))
        {
            var projection = File.ReadAllText(prj);
            if (!projection.Contains("PROJCS", StringComparison.OrdinalIgnoreCase) && !projection.Contains("PROJCRS", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("투영좌표계만 지원합니다. 경위도 NGI는 미터 투영좌표로 변환하세요.");
            if (!Regex.IsMatch(projection, @"(?:LENGTHUNIT|UNIT)\s*\[\s*""(?:metre|meter|metres|meters)""\s*,\s*1(?:\.0+)?\s*[,\]]", RegexOptions.IgnoreCase))
                throw new InvalidDataException("PRJ의 미터 단위를 확인할 수 없습니다.");
            return projection;
        }

        if (samplePoints.Count > 0 && samplePoints.All(p => Math.Abs(p.X) <= 180 && Math.Abs(p.Y) <= 90))
            throw new InvalidDataException("투영좌표계만 지원합니다. 경위도 NGI는 미터 투영좌표로 변환하세요.");

        var xmlPath = Path.ChangeExtension(ngiPath, ".xml");
        var xmlText = File.Exists(xmlPath) ? string.Join("\n", ReadLinesAutoEncoding(xmlPath)) : "";
        if (!string.IsNullOrWhiteSpace(xmlText))
        {
            var epsgMatch = Regex.Match(xmlText, @"EPSG\s*[:]\s*(\d{4,6})", RegexOptions.IgnoreCase);
            if (epsgMatch.Success) return "EPSG:" + epsgMatch.Groups[1].Value;
        }

        var datum = "";
        if (!string.IsNullOrWhiteSpace(xmlText))
        {
            var crsMatch = Regex.Match(xmlText, @"<좌표계구분코드>\s*([^<]+?)\s*</좌표계구분코드>");
            if (crsMatch.Success) datum = crsMatch.Groups[1].Value.Trim().ToUpperInvariant();
        }

        var sheetCode = "";
        if (!string.IsNullOrWhiteSpace(xmlText))
        {
            var sheetMatch = Regex.Match(xmlText, @"<도엽번호>\s*(\d{7,10})\s*</도엽번호>");
            if (sheetMatch.Success) sheetCode = sheetMatch.Groups[1].Value;
        }
        if (sheetCode.Length == 0)
        {
            var fileMatch = Regex.Match(Path.GetFileNameWithoutExtension(ngiPath), @"(?:^|_)(\d{8,9})(?:_|$)");
            if (fileMatch.Success) sheetCode = fileMatch.Groups[1].Value;
        }

        if (datum.Contains("GRS80", StringComparison.OrdinalIgnoreCase) && sheetCode.Length >= 3 && samplePoints.Count > 0)
        {
            if (int.TryParse(sheetCode[..2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var latDeg) && latDeg is >= 33 and <= 39)
            {
                var lonDigit = sheetCode[2] - '0';
                var avgY = samplePoints.Average(p => p.Y);
                var expectedY600 = 600000.0 - (38.0 - (latDeg + 0.5)) * 111000.0;
                var expectedY500 = 500000.0 - (38.0 - (latDeg + 0.5)) * 111000.0;
                var is2010Datum = Math.Abs(avgY - expectedY600) <= Math.Abs(avgY - expectedY500);
                var epsg = (lonDigit, is2010Datum) switch
                {
                    (4 or 5, true) => "EPSG:5185",
                    (6 or 7, true) => "EPSG:5186",
                    (8 or 9, true) => "EPSG:5187",
                    (0 or 1, true) => "EPSG:5188",
                    (4 or 5, false) => "EPSG:5180",
                    (6 or 7, false) => "EPSG:5181",
                    (8 or 9, false) => "EPSG:5182",
                    (0 or 1, false) => "EPSG:5183",
                    _ => "NGI:GRS80"
                };
                return epsg;
            }
        }

        if (datum.Contains("GRS80", StringComparison.OrdinalIgnoreCase)) return "NGI:GRS80";
        if (datum.Contains("BESSEL", StringComparison.OrdinalIgnoreCase)) return "NGI:BESSEL";
        return "NGI:PROJECTED";
    }
}
