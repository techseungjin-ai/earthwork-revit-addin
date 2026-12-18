using System.Globalization;
using System.Text.RegularExpressions;
using NetTopologySuite.Geometries;
using NetTopologySuite.Geometries.Utilities;
using NetTopologySuite.Operation.Union;
using NetTopologySuite.Simplify;

namespace CivilBim.Core;

public enum SiteDataFormat { Auto, Shp, Ngi }

public sealed record SiteCrop(double Width,double Height,double? CenterEasting=null,double? CenterNorthing=null)
{
    public bool IsEnabled => Width>0 && Height>0;
    public void Validate()
    {
        Guard.Finite(Width,Height);
        if(Width<0 || Height<0)throw new InvalidDataException("범위 자르기 가로/세로는 0 이상이어야 합니다.");
        if((Width>0)!=(Height>0))throw new InvalidDataException("범위 자르기를 사용하려면 가로(동서)와 세로(남북) 폭을 모두 0보다 크게 입력하세요.");
        if(CenterEasting.HasValue!=CenterNorthing.HasValue)throw new InvalidDataException("자르기 중심 좌표는 E와 N을 함께 입력하거나 둘 다 비워 두세요.");
        if(CenterEasting.HasValue)Guard.Finite(CenterEasting.Value,CenterNorthing!.Value);
    }
}

public sealed record SiteFolderInfo(int ShpContourCount,int NgiFileCount)
{
    public bool HasShp => ShpContourCount>0;
    public bool HasNgi => NgiFileCount>0;
}

public sealed record BuildingFootprint(string Id,Geometry Footprint,double Height);
public sealed class SiteDataset
{
    public SiteFrame Frame {get;private set;}=new("",0,0);
    public SiteDataFormat ResolvedFormat {get;private set;}=SiteDataFormat.Shp;
    public Envelope FullBounds {get;private set;}=new();
    public Envelope AppliedBounds {get;private set;}=new();
    public int ContourSheetCount {get;private set;}
    public List<Point3> Points {get;private set;}=[];
    public Geometry Roads {get;private set;}=Polygons.Factory.CreatePolygon();
    public List<BuildingFootprint> Buildings {get;}=[];
    public List<string> Log {get;}=[];

    public static SiteFolderInfo InspectFolder(string root)
    {
        if(string.IsNullOrWhiteSpace(root)||!Directory.Exists(root))return new(0,0);
        var shp=Directory.GetFiles(root,"*.shp",SearchOption.AllDirectories)
            .Count(p=>Regex.IsMatch(Path.GetFileNameWithoutExtension(p),"(?:^|_)F0010000$",RegexOptions.IgnoreCase));
        var ngi=Directory.GetFiles(root,"*.ngi",SearchOption.AllDirectories).Length;
        return new(shp,ngi);
    }

    public static SiteDataset Load(string root,int scale,double spacing,double floorHeight=3.3,SiteFrame? frame=null,double rotationDegrees=0,Point3? rotationPivot=null,SiteDataFormat format=SiteDataFormat.Auto,SiteCrop? crop=null)
    {
        if(!Directory.Exists(root))throw new InvalidDataException("수치지도(SHP 또는 NGI/NDA) 묶음 폴더를 지정하세요.");
        if(scale<1 || spacing<=0 || floorHeight<=0)throw new InvalidDataException("축척/샘플 간격/층고를 확인하세요.");
        Guard.Finite(rotationDegrees);
        crop?.Validate();
        var result=new SiteDataset();

        var allShp=Directory.GetFiles(root,"*.shp",SearchOption.AllDirectories).Order(StringComparer.OrdinalIgnoreCase).ToList();
        var allNgi=Directory.GetFiles(root,"*.ngi",SearchOption.AllDirectories).Order(StringComparer.OrdinalIgnoreCase).ToList();
        List<string> FindShp(string code)=>allShp.Where(p=>Regex.IsMatch(Path.GetFileNameWithoutExtension(p),$"(?:^|_){code}$",RegexOptions.IgnoreCase)).ToList();

        var shpContours=FindShp("F0010000");
        var resolved=format switch
        {
            SiteDataFormat.Shp => SiteDataFormat.Shp,
            SiteDataFormat.Ngi => SiteDataFormat.Ngi,
            _ => (shpContours.Count>0, allNgi.Count>0) switch
            {
                (true,false) => SiteDataFormat.Shp,
                (false,true) => SiteDataFormat.Ngi,
                (true,true) => throw new InvalidDataException($"선택한 폴더 하위에 SHP({shpContours.Count}개 도엽)와 NGI/NDA({allNgi.Count}개 파일)가 함께 있습니다. 데이터 형식을 'SHP' 또는 'NGI/NDA'로 지정하거나 해당 하위 폴더를 선택하세요."),
                _ => throw new InvalidDataException("하위 폴더에서 등고선 *F0010000.shp 또는 *.ngi 파일을 찾지 못했습니다.")
            }
        };
        result.ResolvedFormat=resolved;

        var terrain=new List<ShapeDataset>();
        var spotDatasets=new List<(string File,ShapeDataset Data)>();
        var roadDatasets=new List<(string File,ShapeDataset Data)>();
        var buildingDatasets=new List<(string File,ShapeDataset Data)>();
        string projection;

        if(resolved==SiteDataFormat.Shp)
        {
            if(shpContours.Count==0)throw new InvalidDataException("하위 폴더에서 등고선 *F0010000.shp를 찾지 못했습니다.");
            terrain=shpContours.Select(ShapeDataset.Load).ToList();
            projection=terrain[0].Projection.Trim();
            for(var i=0;i<terrain.Count;i++)ProjectionComparison.RequireSame(projection,terrain[i].Projection,shpContours[i]);
            foreach(var file in FindShp("F0020000"))
            {
                var d=ShapeDataset.Load(file);ProjectionComparison.RequireSame(projection,d.Projection,file);
                spotDatasets.Add((file,d));
            }
            var roads=FindShp("A0010000").Where(p=>Path.GetFileName(p).Contains("A_",StringComparison.OrdinalIgnoreCase)).ToList();
            if(roads.Count==0)roads=FindShp("A0010000").Where(p=>ShapeTypeOf(p) is 5 or 15).ToList();
            foreach(var file in roads)
            {
                var d=ShapeDataset.Load(file);ProjectionComparison.RequireSame(projection,d.Projection,file);
                roadDatasets.Add((file,d));
            }
            foreach(var file in FindShp("B0010000"))
            {
                var d=ShapeDataset.Load(file);ProjectionComparison.RequireSame(projection,d.Projection,file);
                buildingDatasets.Add((file,d));
            }
        }
        else
        {
            if(allNgi.Count==0)throw new InvalidDataException("하위 폴더에서 *.ngi 수치지형도 파일을 찾지 못했습니다.");
            var sheets=allNgi.Select(p=>NgiDataset.Load(p,NgiDataset.DefaultSiteLayers)).ToList();
            projection=sheets[0].Projection.Trim();
            foreach(var sheet in sheets)
            {
                ProjectionComparison.RequireSame(projection,sheet.Projection,sheet.SourcePath);
                if(sheet.Layers.TryGetValue("F0010000",out var c)&&c.Features.Count>0)terrain.Add(c);
                if(sheet.Layers.TryGetValue("F0020000",out var sp)&&sp.Features.Count>0)spotDatasets.Add((sheet.SourcePath,sp));
                if(sheet.Layers.TryGetValue("A0010000",out var rd)&&rd.Features.Count>0)roadDatasets.Add((sheet.SourcePath,rd));
                if(sheet.Layers.TryGetValue("B0010000",out var bd)&&bd.Features.Count>0)buildingDatasets.Add((sheet.SourcePath,bd));
            }
            if(terrain.Count==0)throw new InvalidDataException("NGI 파일에서 등고선 레이어(F0010000)를 찾지 못했습니다.");
        }

        result.ContourSheetCount=terrain.Count;
        var raw=terrain.SelectMany(d=>d.Features).SelectMany(f=>f.Parts).SelectMany(p=>p).ToList();
        if(raw.Count==0)throw new InvalidDataException("등고선 점이 없습니다.");
        var fullMinX=raw.Min(p=>p.X);var fullMaxX=raw.Max(p=>p.X);
        var fullMinY=raw.Min(p=>p.Y);var fullMaxY=raw.Max(p=>p.Y);
        result.FullBounds=new Envelope(fullMinX,fullMaxX,fullMinY,fullMaxY);
        var fullCenterX=(fullMinX+fullMaxX)/2;var fullCenterY=(fullMinY+fullMaxY)/2;

        Envelope? clipEnv=null;
        var originX=fullCenterX;var originY=fullCenterY;
        if(crop is {IsEnabled:true})
        {
            var cx=crop.CenterEasting??fullCenterX;
            var cy=crop.CenterNorthing??fullCenterY;
            clipEnv=new Envelope(cx-crop.Width/2,cx+crop.Width/2,cy-crop.Height/2,cy+crop.Height/2);
            if(!clipEnv.Intersects(result.FullBounds))
                throw new InvalidDataException($"지정한 범위(E {clipEnv.MinX:F1}~{clipEnv.MaxX:F1}, N {clipEnv.MinY:F1}~{clipEnv.MaxY:F1})가 수치지도 전체 범위(E {fullMinX:F1}~{fullMaxX:F1}, N {fullMinY:F1}~{fullMaxY:F1})와 겹치지 않습니다.");
            result.AppliedBounds=clipEnv;
            originX=cx;originY=cy;
        }
        else
        {
            result.AppliedBounds=result.FullBounds;
        }

        result.Frame=frame??new(ProjectionId(projection),originX,originY,0,rotationDegrees);
        result.Frame.Validate();
        // Repair/simplify topology in one fixed orientation. Rotate the completed dataset
        // once so rotation cannot change which near-collinear vertices are retained.
        var readingFrame=result.Frame with {RotationDegrees=0};
        if(rotationPivot is Point3 pivot)result.Frame=readingFrame.RotateAbout(pivot,result.Frame.RotationDegrees);

        Geometry? localClipPoly=null;
        if(clipEnv!=null)
        {
            var minLocal=readingFrame.ToLocal(new Point3(clipEnv.MinX,clipEnv.MinY));
            var maxLocal=readingFrame.ToLocal(new Point3(clipEnv.MaxX,clipEnv.MaxY));
            localClipPoly=Polygons.Factory.ToGeometry(new Envelope(minLocal.X,maxLocal.X,minLocal.Y,maxLocal.Y));
        }

        var survey=new List<Point3>();
        foreach(var d in terrain)
        {
            var field=Field(d,"등고수치","등고선","수치","표고","ELEVATION","ELEV","HEIGHT","Z");
            survey.AddRange(d.TerrainPoints(field,spacing,2000000,clipEnv));
        }
        foreach(var (_,d) in spotDatasets)
        {
            var field=Field(d,"표고수치","수치","표고","표고값","높이","ELEVATION","ELEV","HEIGHT","Z");
            foreach(var f in d.Features.Where(f=>!f.Deleted))
            foreach(var p in f.Parts.SelectMany(p=>p))
            {
                if(clipEnv!=null && !clipEnv.Contains(p.X,p.Y))continue;
                var z=p.Z;
                if(field.Length>0 && f.Attributes.TryGetValue(field,out var value) && double.TryParse(value,NumberStyles.Float,CultureInfo.InvariantCulture,out var n))z=n;
                else if(f.Type is not (11 or 18))continue;
                survey.Add(p with {Z=z});
            }
        }
        var unique=new Dictionary<(long,long),Point3>();
        foreach(var p in survey)
        {
            var q=readingFrame.ToLocal(p);var key=((long)Math.Round(q.X*1000),(long)Math.Round(q.Y*1000));
            if(unique.TryGetValue(key,out var old)&&Math.Abs(old.Z-q.Z)>.1)throw new InvalidDataException("도엽 경계/표고점의 같은 위치에 표고가 충돌합니다.");unique[key]=q;
        }
        if(unique.Count<3)throw new InvalidDataException("지정한 범위 안에 지형점이 3개 미만입니다. 범위 크기나 중심 좌표를 확인하세요.");
        result.Points=unique.Values.ToList();
        var formatLabel=resolved==SiteDataFormat.Ngi?"NGI/NDA":"SHP";
        result.Log.Add($"원본 입력점 {result.Points.Count:N0}개 전체 유지 ({formatLabel}). 자동 점 삭제 없음. 사용자 지정 감소율은 Revit 지형 솔리드 단순화에서만 적용합니다.");
        result.Log.Add($"등고선 {terrain.Count}개 도엽, 표고점 {spotDatasets.Count}개 파일, 입력 {unique.Count:N0}점 → 생성 {result.Points.Count:N0}점. 원본 1:{scale}; 샘플 간격 {spacing:F1}m.");
        if(clipEnv!=null)result.Log.Add($"범위 자르기 적용: 가로 {clipEnv.Width:F1}m × 세로 {clipEnv.Height:F1}m (중심 E={originX:F2}, N={originY:F2} / 전체 {result.FullBounds.Width:F1}×{result.FullBounds.Height:F1}m).");
        result.Log.Add($"좌표계 {result.Frame.Crs}, 자동 원점 E={result.Frame.Easting:F3}, N={result.Frame.Northing:F3}");
        result.Log.Add($"대지 회전 {result.Frame.RotationDegrees:F3}° (평면 위에서 +반시계 / -시계). {formatLabel}와 시추공에 동일한 원점·회전 적용. 공유좌표 변경 없음.");

        var roadGeometries=new List<Geometry>();
        foreach(var (_,d) in roadDatasets)
        {
            foreach(var f in d.Features.Where(f=>!f.Deleted && f.Type is 5 or 15))
            {
                if(clipEnv!=null && !FeatureIntersects(f,clipEnv))continue;
                try
                {
                    var g=Polygons.FromFeature(f,readingFrame);
                    if(localClipPoly!=null)g=g.Intersection(localClipPoly);
                    if(!g.IsEmpty && g.Area>.01)roadGeometries.Add(g);
                }
                catch(Exception ex){result.Log.Add($"도로 레코드 {f.Number} 제외: {ex.Message}");}
            }
        }
        if(roadGeometries.Count>0)result.Roads=TopologyPreservingSimplifier.Simplify(UnaryUnionOp.Union(roadGeometries),.01);
        result.Log.Add($"도로 면 {roadGeometries.Count}개 → 중복/접합 정리 {Polygons.Enumerate(result.Roads).Count()}개 구획.");

        var seen=new HashSet<string>(StringComparer.Ordinal);
        foreach(var (_,d) in buildingDatasets)
        {
            foreach(var f in d.Features.Where(f=>!f.Deleted && f.Type is 5 or 15))
            {
                if(clipEnv!=null && !FeatureIntersects(f,clipEnv))continue;
                try
                {
                    var g=Polygons.FromFeature(f,readingFrame);if(g.IsEmpty)continue;
                    var id=f.Attributes.GetValueOrDefault("UFID","").Trim();if(id.Length==0)id=g.Normalized().AsText();if(!seen.Add(id))continue;
                    if(localClipPoly!=null)g=g.Intersection(localClipPoly);
                    if(g.IsEmpty || g.Area<=.01)continue;
                    var floors=Number(f,"층수","지상층","지상층수","FLOORS","NUM_FLOORS");
                    var height=Number(f,"건물높이","높이","HEIGHT","HGT");
                    if(height<=0)height=(floors>0?floors:1)*floorHeight;
                    if(height>600)throw new InvalidDataException("건물 높이가 600m를 넘습니다. 높이 단위/필드를 확인하세요.");
                    result.Buildings.Add(new(id,g,height));
                }
                catch(Exception ex){result.Log.Add($"건물 레코드 {f.Number} 제외: {ex.Message}");}
            }
        }
        if(result.Frame.RotationDegrees!=0)
        {
            var center=rotationPivot??new Point3();
            result.Points=result.Points.Select(p=>result.Frame.ToLocal(readingFrame.ToSurvey(p))).ToList();
            var transform=AffineTransformation.RotationInstance(result.Frame.RotationDegrees*Math.PI/180,center.X,center.Y);
            result.Roads=transform.Transform(result.Roads);
            for(var i=0;i<result.Buildings.Count;i++)result.Buildings[i]=result.Buildings[i] with {Footprint=transform.Transform(result.Buildings[i].Footprint)};
        }
        result.Log.Add($"주변 건물 {result.Buildings.Count}동 (실 높이 필드 우선, 없으면 층수×{floorHeight}m).");return result;
    }
    private static bool FeatureIntersects(ShapeFeature f,Envelope env)
    {
        var box=new Envelope();
        foreach(var pt in f.Parts.SelectMany(p=>p))box.ExpandToInclude(pt.X,pt.Y);
        return !box.IsNull && box.Intersects(env);
    }
    private static int ShapeTypeOf(string p){using var f=File.OpenRead(p);using var r=new BinaryReader(f);f.Position=32;return r.ReadInt32();}
    private static string Field(ShapeDataset d,params string[] names)=>names.FirstOrDefault(n=>d.Features.Any(f=>f.Attributes.ContainsKey(n)))??"";
    private static double Number(ShapeFeature f,params string[] names)
    {
        foreach(var n in names)if(f.Attributes.TryGetValue(n,out var s)&&double.TryParse(s,NumberStyles.Float,CultureInfo.InvariantCulture,out var v)&&double.IsFinite(v))return v;return 0;
    }
    public static string ProjectionId(string wkt)
    {
        var trimmed=wkt.Trim();
        if(trimmed.StartsWith("EPSG:",StringComparison.OrdinalIgnoreCase)||trimmed.StartsWith("NGI:",StringComparison.OrdinalIgnoreCase))
            return trimmed.ToUpperInvariant();
        var match=Regex.Matches(wkt,@"AUTHORITY\s*\[\s*""EPSG""\s*,\s*""(\d+)""\s*\]",RegexOptions.IgnoreCase);
        if(match.Count>0)return "EPSG:"+match[^1].Groups[1].Value;
        if(wkt.Contains("Korea_2000_Central_Belt_2010",StringComparison.OrdinalIgnoreCase))return "EPSG:5186";
        return "WKT:"+Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(wkt)))[..16];
    }
}

public static class Polygons
{
    public static GeometryFactory Factory {get;}=new(new PrecisionModel());
    public static Geometry FromFeature(ShapeFeature feature,SiteFrame frame)
    {
        Geometry output=Factory.CreatePolygon();
        foreach(var part in feature.Parts)
        {
            var points=part.Select(frame.ToLocal).Select(p=>new Coordinate(p.X,p.Y)).DistinctConsecutive().ToList();
            if(points.Count<3)continue;if(!points[0].Equals2D(points[^1]))points.Add(points[0].Copy());
            var ring=Factory.CreatePolygon(points.ToArray());var clean=GeometryFixer.Fix(ring);
            if(clean.Area>.01)output=output.SymmetricDifference(clean);
        }
        return TopologyPreservingSimplifier.Simplify(GeometryFixer.Fix(output),.005);
    }
    public static IEnumerable<Polygon> Enumerate(Geometry g)
    {
        if(g is Polygon p){if(!p.IsEmpty && p.Area>.01)yield return p;}
        else for(var i=0;i<g.NumGeometries;i++)foreach(var part in Enumerate(g.GetGeometryN(i)))yield return part;
    }
    private static IEnumerable<Coordinate> DistinctConsecutive(this IEnumerable<Coordinate> points)
    {Coordinate? last=null;foreach(var p in points){if(last==null || !p.Equals2D(last)){yield return p;last=p;}}}
}
