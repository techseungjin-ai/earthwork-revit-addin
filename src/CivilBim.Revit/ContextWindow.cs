using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using Autodesk.Revit.DB;
using CivilBim.Core;
using Microsoft.Win32;

namespace CivilBim.Revit;

public sealed class ContextWindow : ModelessWindow
{
    public Settings Settings {get;}
    public ContextWindow(Document doc,Settings s)
    {
        Settings=s;Title="CivilBIM · SHP / NGI 지형 · 도로 · 주변건물";Width=740;Height=900;MinHeight=650;WindowStartupLocation=WindowStartupLocation.CenterOwner;
        var root=new StackPanel {Margin=new(24)};Content=new ScrollViewer {Content=root,VerticalScrollBarVisibility=ScrollBarVisibility.Auto};
        root.Children.Add(new TextBlock {Text="수치지도(SHP / NGI·NDA) 폴더로 대지 작성",FontSize=23,FontWeight=FontWeights.SemiBold,Margin=new(0,0,0,8)});
        root.Children.Add(new TextBlock {Text="하위 도엽 폴더의 SHP 또는 국토지리정보원 NGI/NDA를 함께 읽어 지형·도로 구획·건물 매스를 작성합니다.",TextWrapping=TextWrapping.Wrap,Margin=new(0,0,0,14)});
        TextBox Text(string label,string value){root.Children.Add(new TextBlock {Text=label,Margin=new(0,8,0,4)});var t=new TextBox {Text=value,Padding=new(7)};root.Children.Add(t);return t;}
        ComboBox Choice(string label,FamilyChoice[] choices,string id)
        {root.Children.Add(new TextBlock {Text=label,Margin=new(0,8,0,4)});var c=new ComboBox {ItemsSource=choices,MinHeight=32};c.SelectedItem=choices.FirstOrDefault(x=>x.Id==id)??choices.FirstOrDefault();root.Children.Add(c);return c;}
        (TextBox Left,TextBox Right) Pair(string leftLabel,string leftValue,string rightLabel,string rightValue)
        {
            var grid=new System.Windows.Controls.Grid {Margin=new(0,8,0,0)};
            grid.ColumnDefinitions.Add(new ColumnDefinition {Width=new GridLength(1,GridUnitType.Star)});
            grid.ColumnDefinitions.Add(new ColumnDefinition {Width=new GridLength(12)});
            grid.ColumnDefinitions.Add(new ColumnDefinition {Width=new GridLength(1,GridUnitType.Star)});
            var lp=new StackPanel();lp.Children.Add(new TextBlock {Text=leftLabel,Margin=new(0,0,0,4)});var lt=new TextBox {Text=leftValue,Padding=new(7)};lp.Children.Add(lt);
            var rp=new StackPanel();rp.Children.Add(new TextBlock {Text=rightLabel,Margin=new(0,0,0,4)});var rt=new TextBox {Text=rightValue,Padding=new(7)};rp.Children.Add(rt);
            System.Windows.Controls.Grid.SetColumn(lp,0);System.Windows.Controls.Grid.SetColumn(rp,2);
            grid.Children.Add(lp);grid.Children.Add(rp);root.Children.Add(grid);
            return (lt,rt);
        }

        var folder=Text("수치지도 묶음 폴더 (SHP 또는 NGI/NDA)",s.SiteFolder);
        var folderBar=new DockPanel {Margin=new(0,4,0,0)};
        var browse=new Button {Content="폴더 찾기",Padding=new(10,5,10,5)};DockPanel.SetDock(browse,Dock.Right);
        var folderInfo=new TextBlock {VerticalAlignment=VerticalAlignment.Center,TextWrapping=TextWrapping.Wrap,Margin=new(0,0,10,0)};
        folderBar.Children.Add(browse);folderBar.Children.Add(folderInfo);root.Children.Add(folderBar);

        var formats=new[]
        {
            new FamilyChoice(nameof(SiteDataFormat.Auto),"자동 감지 (SHP 또는 NGI/NDA)"),
            new FamilyChoice(nameof(SiteDataFormat.Shp),"SHP (*.shp + *.dbf + *.prj)"),
            new FamilyChoice(nameof(SiteDataFormat.Ngi),"NGI / NDA (*.ngi + *.nda)")
        };
        var formatBox=Choice("수치지도 데이터 형식",formats,s.SiteFormat.ToString());

        void UpdateFolderInfo()
        {
            var path=folder.Text.Trim();
            if(string.IsNullOrWhiteSpace(path)||!Directory.Exists(path)){folderInfo.Text="폴더를 선택하면 SHP / NGI 도엽 수를 표시합니다.";return;}
            try
            {
                var info=SiteDataset.InspectFolder(path);
                folderInfo.Text=(info.HasShp,info.HasNgi) switch
                {
                    (true,true)=>$"감지됨: SHP {info.ShpContourCount}도엽 + NGI {info.NgiFileCount}파일 (위 데이터 형식에서 하나를 선택하세요)",
                    (true,false)=>$"감지됨: SHP 등고선 {info.ShpContourCount}도엽",
                    (false,true)=>$"감지됨: NGI/NDA {info.NgiFileCount}도엽",
                    _=>"하위 폴더에서 등고선 SHP(*F0010000.shp) 또는 *.ngi를 찾지 못했습니다."
                };
            }
            catch { folderInfo.Text="폴더 내용을 읽을 수 없습니다."; }
        }
        folder.TextChanged+=(_,_)=>UpdateFolderInfo();
        browse.Click+=(_,_)=>{var d=new OpenFolderDialog {Title="수치지도(SHP 또는 NGI/NDA) 도엽을 포함한 상위 폴더"};if(d.ShowDialog(this)==true){folder.Text=d.FolderName;UpdateFolderInfo();}};
        UpdateFolderInfo();

        var types=new FilteredElementCollector(doc).OfClass(typeof(ToposolidType)).Cast<ToposolidType>().OrderBy(t=>t.Name).Select(t=>new FamilyChoice(t.UniqueId,t.Name)).ToArray();
        var terrain=Choice("지형 유형 (Toposolid)",types,s.TerrainType);var road=Choice("도로 구획 유형 (Toposolid)",types,s.RoadType);
        var materials=new FilteredElementCollector(doc).OfClass(typeof(Material)).Cast<Material>().OrderBy(m=>m.Name).Select(m=>new FamilyChoice(m.UniqueId,m.Name)).ToArray();
        var material=Choice("주변 건물 매스 재질",materials,s.BuildingMaterial);

        var (scale,offset)=Pair("원본 축척 분모 (1000 / 2500 / 5000 등)",s.Scale.ToString(CultureInfo.InvariantCulture),"도로 구획 돌출 높이 (mm)",(s.RoadOffset*1000).ToString(CultureInfo.InvariantCulture));

        var revitLimit=ContextBuilder.RevitMaxToposolidPoints();
        root.Children.Add(new TextBlock {Text=$"범위 자르기 · 0=전체 범위 (현재 Revit 정점 한도: {revitLimit:N0}개)",FontWeight=FontWeights.SemiBold,Margin=new(0,14,0,0)});
        var (cropW,cropH)=Pair("가로 동서 폭 (m · 예: 500)",s.SiteCropWidth.ToString(CultureInfo.InvariantCulture),"세로 남북 폭 (m · 예: 500)",s.SiteCropHeight.ToString(CultureInfo.InvariantCulture));
        var (cropE,cropN)=Pair("자르기 중심 E (m · 비우면 도엽 중심)",s.SiteCropCenterE?.ToString(CultureInfo.InvariantCulture)??"","자르기 중심 N (m · 비우면 도엽 중심)",s.SiteCropCenterN?.ToString(CultureInfo.InvariantCulture)??"");
        var previewBtn=new Button {Content="범위 · 지형점 수 미리보기",Padding=new(9),Margin=new(0,7,0,0)};root.Children.Add(previewBtn);
        var previewText=new TextBlock {Text="범위 자르기를 지정하면 해당 사각형 영역의 등고선·표고점·도로·건물만 정밀하게 잘라 생성합니다. 생성 전 미리보기로 점 수가 Revit 한도 이내인지 확인할 수 있습니다.",TextWrapping=TextWrapping.Wrap,Margin=new(0,6,0,0)};root.Children.Add(previewText);

        var rotation=Text("대지 회전각 (°) · 평면 위에서 +반시계 / -시계",s.Frame.RotationDegrees.ToString(CultureInfo.InvariantCulture));rotation.Name="SiteRotation";
        var pivotText=new TextBlock {TextWrapping=TextWrapping.Wrap,Margin=new(0,6,0,0)};root.Children.Add(pivotText);
        void ShowPivot()=>pivotText.Text=s.SiteRotationPivot is Point3 p?$"회전 중심: Revit X={p.X:F3}, Y={p.Y:F3}m (자동 원점 기준)":"회전 중심: 적용 범위 중심 / 생성 모델 내부 원점";ShowPivot();
        var align=new Button {Content="Revit 북방향 두 선 → 생성 회전각 · 중심점 설정",Padding=new(9),Margin=new(0,7,0,0)};root.Children.Add(align);align.Click+=(_,_)=>Api(app=>ModelessHost.Open(app,"대지생성방향",()=>new SiteAlignmentWindow((angle,pivot)=>{if(WasClosed)throw new InvalidDataException("수치지도 생성 창을 다시 여세요.");rotation.Text=angle.ToString("G17",CultureInfo.InvariantCulture);s.SiteRotationPivot=pivot;ShowPivot();SetStatus("회전각/중심점 설정 완료. 지형·도로·주변 건물 생성 버튼을 누르세요.");})));
        var resetPivot=new Button {Content="회전 중심을 적용 범위 중심으로 초기화",Padding=new(6),Margin=new(0,5,0,0)};root.Children.Add(resetPivot);resetPivot.Click+=(_,_)=>{s.SiteRotationPivot=null;ShowPivot();};
        root.Children.Add(new TextBlock {Text="선에서 구한 각도와 중심점은 생성 버튼을 누를 때 지형·도로·건물 및 시추 좌표에 함께 적용합니다. 좌표 원점과 표고 필드는 자동으로 찾으며 지도 축척으로 좌표를 확대하지 않습니다.",TextWrapping=TextWrapping.Wrap,Margin=new(0,8,0,0)});

        var reduction=Text("지형점 감소율 (%) · 0=전체 유지 / 예:30=약30% 감소",s.TerrainReductionPercent.ToString(CultureInfo.InvariantCulture));
        root.Children.Add(new TextBlock {Text="범위 안의 전체 점으로 지형을 먼저 생성한 뒤, 감소율이 0보다 크면 Revit 지형 솔리드 단순화를 한 번 적용합니다.",TextWrapping=TextWrapping.Wrap,Margin=new(0,6,0,8)});

        static double? OptionalNumber(string raw)
        {
            var t=raw.Trim();
            if(t.Length==0)return null;
            var v=Guard.Number(t);Guard.Finite(v);return v;
        }

        SiteDataFormat SelectedFormat()=>Enum.TryParse<SiteDataFormat>(((FamilyChoice?)formatBox.SelectedItem)?.Id,out var f)?f:SiteDataFormat.Auto;
        (int ScaleVal,double SamplingVal,SiteCrop? CropVal) ReadLoadInputs()
        {
            if(!Directory.Exists(folder.Text.Trim()))throw new InvalidDataException("수치지도 상위 폴더를 선택하세요.");
            var sc=int.Parse(scale.Text.Trim(),CultureInfo.InvariantCulture);
            if(sc<1)throw new InvalidDataException("축척 분모는 양수여야 합니다.");
            var sp=sc<=1000?2.0:sc<=5000?5.0:10.0;
            var w=string.IsNullOrWhiteSpace(cropW.Text)?0:Guard.Number(cropW.Text.Trim());
            var h=string.IsNullOrWhiteSpace(cropH.Text)?0:Guard.Number(cropH.Text.Trim());
            var ce=OptionalNumber(cropE.Text);
            var cn=OptionalNumber(cropN.Text);
            SiteCrop? crop=w>0||h>0||ce.HasValue||cn.HasValue?new SiteCrop(w,h,ce,cn):null;
            crop?.Validate();
            return (sc,sp,crop);
        }

        previewBtn.Click+=(_,_)=>
        {
            try
            {
                var (sc,sp,crop)=ReadLoadInputs();
                var data=SiteDataset.Load(folder.Text.Trim(),sc,sp,s.BuildingFloorHeight,format:SelectedFormat(),crop:crop);
                var fmt=data.ResolvedFormat==SiteDataFormat.Ngi?"NGI/NDA":"SHP";
                var fullCenterX=(data.FullBounds.MinX+data.FullBounds.MaxX)/2;
                var fullCenterY=(data.FullBounds.MinY+data.FullBounds.MaxY)/2;
                var ok=data.Points.Count<=revitLimit;
                var verdict=ok
                    ?$"✅ 생성 가능 ({data.Points.Count:N0} / {revitLimit:N0}점)"
                    :$"⚠️ Revit 한도 초과 ({data.Points.Count:N0} / {revitLimit:N0}점) → 가로·세로 범위를 줄이거나 축척 분모를 높이세요.";
                var roadCount=Polygons.Enumerate(data.Roads).Count();
                previewText.Text=
                    $"형식: {fmt} ({data.ContourSheetCount}도엽) · 좌표계: {data.Frame.Crs}\n"+
                    $"전체 범위: {data.FullBounds.Width:F0}×{data.FullBounds.Height:F0}m (중심 E={fullCenterX:F1}, N={fullCenterY:F1})\n"+
                    $"적용 범위: {data.AppliedBounds.Width:F0}×{data.AppliedBounds.Height:F0}m · 도로 {roadCount}구획 · 건물 {data.Buildings.Count}동\n"+
                    verdict;
                SetStatus(verdict,!ok);
            }
            catch(Exception ex){SetStatus(ex.Message,true);}
        };

        var create=new Button {Content="지형 · 도로 · 주변 건물 생성",Padding=new(14,10,14,10)};root.Children.Add(create);
        create.Click+=(_,_)=>
        {
            try
            {
                var (sc,sp,crop)=ReadLoadInputs();
                s.SiteFolder=folder.Text.Trim();s.SiteFormat=SelectedFormat();
                s.TerrainType=((FamilyChoice?)terrain.SelectedItem)?.Id??throw new InvalidDataException("지형 유형을 선택하세요.");
                s.RoadType=((FamilyChoice?)road.SelectedItem)?.Id??throw new InvalidDataException("도로 유형을 선택하세요.");
                s.BuildingMaterial=((FamilyChoice?)material.SelectedItem)?.Id??throw new InvalidDataException("건물 재질을 선택하세요.");
                s.Scale=sc;s.Sampling=sp;s.RoadOffset=Guard.Number(offset.Text.Trim())/1000;
                if(s.RoadOffset<=0)throw new InvalidDataException("도로 높이는 양수여야 합니다.");
                s.SiteCropWidth=crop?.Width??0;s.SiteCropHeight=crop?.Height??0;
                s.SiteCropCenterE=crop?.CenterEasting;s.SiteCropCenterN=crop?.CenterNorthing;
                var angle=Guard.Number(rotation.Text.Trim());Guard.Finite(angle);s.Frame=s.Frame with {RotationDegrees=angle};
                s.TerrainReductionPercent=Guard.Number(reduction.Text.Trim());Guard.Finite(s.TerrainReductionPercent);
                if(s.TerrainReductionPercent<0||s.TerrainReductionPercent>=100)throw new InvalidDataException("지형점 감소율은 0 이상 100 미만이어야 합니다.");
                Accept();
            }catch(Exception ex){SetStatus(ex.Message,true);}
        };
        StickyActions(create);
    }
}
