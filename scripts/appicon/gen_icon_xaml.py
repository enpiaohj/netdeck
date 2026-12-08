"""生成 NetDeck 程序图标的 WPF 矢量源（与 RemoteFlow 同系：午夜海军蓝底座 + 蓝宝石立体质感）。
用法：python scripts/appicon/gen_icon_xaml.py scripts/appicon  -> AppIcon.xaml（大尺寸）与 AppIcon-small.xaml（16-32 px 简化）。

图形：网络拓扑，蓝宝石核心节点、四条立体连线、玻璃环与四个玻璃节点（含一个翡翠绿在线节点）。
立体感全部来自矢量（WPF 渲染）。
"""
import sys
from pathlib import Path

out = Path(sys.argv[1])
out.mkdir(parents=True, exist_ok=True)

# 设计网格：底座 824，中心 (412,412)
C = (412, 412)
NODES = [  # (x, y, r, 亮, 中, 暗, 边)
    (196, 236, 66, "#FFD8F8FF", "#FF45C6F7", "#FF1566B8", "#C0BFF2FF"),   # 青
    (628, 236, 66, "#FFD9FFE6", "#FF2FD16E", "#FF0F7A3C", "#C0C8FFDD"),   # 绿（在线）
    (628, 588, 66, "#FFD8F8FF", "#FF45C6F7", "#FF1566B8", "#C0BFF2FF"),
    (196, 588, 66, "#FFD8F8FF", "#FF45C6F7", "#FF1566B8", "#C0BFF2FF"),
]
CAPS = 'StrokeLineJoin="Round" StrokeStartLineCap="Round" StrokeEndLineCap="Round"'


def grad(stops, start="0,0", end="0,1", mode="RelativeToBoundingBox"):
    s = "".join(f'<GradientStop Color="{c}" Offset="{o}" />' for c, o in stops)
    return f'<LinearGradientBrush StartPoint="{start}" EndPoint="{end}" MappingMode="{mode}">{s}</LinearGradientBrush>'


def path(data, thick, brush, top=0, left=0, extra="", effect=""):
    pos = (f' Canvas.Top="{top}"' if top else "") + (f' Canvas.Left="{left}"' if left else "")
    if brush.startswith("<"):
        stroke_attr, body = "", f"<Path.Stroke>{brush}</Path.Stroke>"
    else:
        stroke_attr, body = f' Stroke="{brush}"', ""
    eff = f"<Path.Effect>{effect}</Path.Effect>" if effect else ""
    return f'<Path Data="{data}" StrokeThickness="{thick}" {CAPS}{stroke_attr}{pos} {extra}>{body}{eff}</Path>'


def masked(data, thick, layers):
    mask = (f'<Canvas.OpacityMask><VisualBrush Stretch="None" AlignmentX="Left" AlignmentY="Top" '
            f'ViewboxUnits="Absolute" Viewbox="0,0,824,824" ViewportUnits="Absolute" Viewport="0,0,824,824">'
            f'<VisualBrush.Visual><Canvas Width="824" Height="824">{path(data, thick, "#FF000000")}</Canvas>'
            f'</VisualBrush.Visual></VisualBrush></Canvas.OpacityMask>')
    return f'<Canvas Width="824" Height="824">{mask}{"".join(layers)}</Canvas>'


def sphere(cx, cy, r, light, mid, dark, rim, depth=14):
    """玻璃球：接触阴影、厚度、径向渐变球体、外圈亮边、镜面高光。"""
    x, y = cx - r, cy - r
    d = 2 * r
    return "".join([
        f'<Ellipse Width="{d + 20}" Height="{d + 20}" Canvas.Left="{x - 10}" Canvas.Top="{y + 40}" Fill="#C0020512">'
        f'<Ellipse.Effect><BlurEffect Radius="30" /></Ellipse.Effect></Ellipse>',
        f'<Ellipse Width="{d}" Height="{d}" Canvas.Left="{x}" Canvas.Top="{y + depth}" Fill="{dark}" />',
        f'<Ellipse Width="{d}" Height="{d}" Canvas.Left="{x}" Canvas.Top="{y}" Stroke="{rim}" StrokeThickness="7">'
        f'<Ellipse.Fill><RadialGradientBrush GradientOrigin="0.35,0.28" Center="0.5,0.5" RadiusX="0.62" RadiusY="0.62">'
        f'<GradientStop Color="{light}" Offset="0" /><GradientStop Color="{mid}" Offset="0.55" /><GradientStop Color="{dark}" Offset="1" />'
        f'</RadialGradientBrush></Ellipse.Fill></Ellipse>',
        f'<Ellipse Width="{d * 0.42}" Height="{d * 0.26}" Canvas.Left="{x + d * 0.2}" Canvas.Top="{y + d * 0.14}" Fill="#A0FFFFFF" '
        f'RenderTransformOrigin="0.5,0.5"><Ellipse.RenderTransform><RotateTransform Angle="-28" /></Ellipse.RenderTransform>'
        f'<Ellipse.Effect><BlurEffect Radius="{d * 0.05}" /></Ellipse.Effect></Ellipse>',
        f'<Ellipse Width="{d * 0.62}" Height="{d * 0.2}" Canvas.Left="{x + d * 0.19}" Canvas.Top="{y + d * 0.76}" Fill="#55FFFFFF">'
        f'<Ellipse.Effect><BlurEffect Radius="{d * 0.06}" /></Ellipse.Effect></Ellipse>',
        f'<Ellipse Width="{d * 0.1}" Height="{d * 0.1}" Canvas.Left="{x + d * 0.3}" Canvas.Top="{y + d * 0.2}" Fill="#FFFFFFFF" />',
    ])


def line(p, q, thick, brush, dy=0, extra="", effect=""):
    return (f'<Line X1="{p[0]}" Y1="{p[1] + dy}" X2="{q[0]}" Y2="{q[1] + dy}" StrokeThickness="{thick}" '
            f'StrokeStartLineCap="Round" StrokeEndLineCap="Round" Stroke="{brush}" {extra}>'
            + (f'<Line.Effect>{effect}</Line.Effect>' if effect else '') + '</Line>')


ring_pts = [(n[0], n[1]) for n in NODES]
ring = "M{},{} L {},{} L {},{} L {},{} Z".format(*[v for pt in ring_pts for v in pt])
DEPTH = 26

g = []
# 地面光晕与接触阴影
g.append(f'<Ellipse Width="560" Height="560" Canvas.Left="{C[0] - 280}" Canvas.Top="{C[1] - 250}" Fill="#402D78FF">'
         f'<Ellipse.Effect><BlurEffect Radius="90" /></Ellipse.Effect></Ellipse>')
g.append(f'<Path Data="{ring}" StrokeThickness="34" StrokeLineJoin="Round" Stroke="#90020512" Canvas.Top="70">'
         f'<Path.Effect><BlurEffect Radius="38" /></Path.Effect></Path>')
for n in NODES:
    g.append(line(C, n, 58, "#C0020512", dy=70, effect='<BlurEffect Radius="42" />'))
# 外圈玻璃环：深厚度 + 玻璃体 + 内侧高光 + 亮边
for dy in range(DEPTH, 0, -2):
    g.append(f'<Path Data="{ring}" StrokeThickness="32" StrokeLineJoin="Round" Stroke="{"#FF0E3A86" if dy > DEPTH * 0.55 else "#FF1B5FB8"}" Canvas.Top="{dy}" />')
g.append(f'<Path Data="{ring}" StrokeThickness="32" StrokeLineJoin="Round" Stroke="#E070D0FF" />')
g.append(f'<Path Data="{ring}" StrokeThickness="16" StrokeLineJoin="Round" Stroke="#A0D8F6FF" Canvas.Top="-5" />')
g.append(f'<Path Data="{ring}" StrokeThickness="5" StrokeLineJoin="Round" Stroke="#C0FFFFFF" Canvas.Top="-10" />')
# 四条蓝宝石连线：深厚度、正面、侧亮边、高光
for n in NODES:
    for dy in range(DEPTH, 0, -2):
        g.append(line(C, n, 50, "#FF0B1560" if dy > DEPTH * 0.6 else "#FF132690", dy=dy))
    g.append(line(C, n, 50, "#FF2B74FF"))
    g.append(line(C, n, 30, "#FF5AAEFF", dy=-6))
    g.append(line(C, n, 12, "#B0D8F0FF", dy=-13))
    g.append(line(C, n, 4, "#E0FFFFFF", dy=-16))
# 外圈节点，再中心核心
for x, y, r, light, mid, dark, rim in NODES:
    g.append(sphere(x, y, r, light, mid, dark, rim, depth=22))
g.append(f'<Ellipse Width="330" Height="330" Canvas.Left="{C[0] - 165}" Canvas.Top="{C[1] - 165}" Stroke="#606FD6FF" StrokeThickness="7" />')
g.append(f'<Ellipse Width="330" Height="330" Canvas.Left="{C[0] - 165}" Canvas.Top="{C[1] - 150}" Stroke="#30000A40" StrokeThickness="7" />')
g.append(sphere(C[0], C[1], 124, "#FFD4ECFF", "#FF3D86FF", "#FF1634C0", "#D0B8E0FF", depth=30))

full = f'''<!-- NetDeck 程序图标（与 RemoteFlow 同系）：午夜海军蓝圆角底座 + 浅内凹槽；
     网络拓扑：蓝宝石核心节点、四条立体连线、玻璃环与四个玻璃节点（含一个翡翠绿在线节点），加深厚度与高光。1024 设计网格，底座 824 居中。
     本文件由 scripts/appicon/gen_icon_xaml.py 生成（勿手改）；scripts/appicon/render-appicon.ps1 渲染为各尺寸。 -->
<Grid Width="1024" Height="1024" xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation">
  <Border Width="800" Height="800" CornerRadius="180" Margin="0,70,0,0" Background="#05081C" Opacity="0.6">
    <Border.Effect><BlurEffect Radius="60" /></Border.Effect>
  </Border>
  <Border Width="824" Height="824" CornerRadius="186" Margin="0,30,0,0">
    <Border.Background>{grad([("#FF0A1338", 0), ("#FF04081E", 1)])}</Border.Background>
  </Border>
  <Border Width="824" Height="824" CornerRadius="186" Margin="0,-10,0,0">
    <Border.Background>{grad([("#FF1E3474", 0), ("#FF111F52", 0.5), ("#FF0A1334", 1)], "0.2,0", "0.8,1")}</Border.Background>
    <Grid>
      <Grid.Clip><RectangleGeometry Rect="0,0,824,824" RadiusX="186" RadiusY="186" /></Grid.Clip>
      <Border Margin="44" CornerRadius="148">
        <Border.Background>{grad([("#FF0B163C", 0), ("#FF0F1D4A", 1)])}</Border.Background>
      </Border>
      <Border Margin="44" CornerRadius="148" BorderThickness="8" Opacity="0.85">
        <Border.BorderBrush>{grad([("#A0020617", 0), ("#00020617", 0.35), ("#00355AB8", 0.75), ("#60355AB8", 1)])}</Border.BorderBrush>
        <Border.Effect><BlurEffect Radius="6" /></Border.Effect>
      </Border>
      <Path Data="M-40,-40 H 864 V 230 C 600,330 260,330 -40,260 Z">
        <Path.Fill>{grad([("#1CFFFFFF", 0), ("#03FFFFFF", 1)])}</Path.Fill>
      </Path>
      <Canvas Width="824" Height="824">{''.join(g)}</Canvas>
    </Grid>
  </Border>
  <Border Width="824" Height="824" CornerRadius="186" Margin="0,-10,0,0" BorderThickness="6">
    <Border.BorderBrush>{grad([("#907FA8FF", 0), ("#00FFFFFF", 0.3), ("#00000000", 0.75), ("#50000418", 1)])}</Border.BorderBrush>
  </Border>
</Grid>
'''

SC = (472, 472)
SN = [(230, 250, "#FF58D0FF"), (714, 238, "#FF34D673"), (722, 700, "#FF58D0FF"), (240, 704, "#FF58D0FF")]
spokes = "".join(f'<Line X1="{SC[0]}" Y1="{SC[1]}" X2="{x}" Y2="{y}" StrokeThickness="70" StrokeStartLineCap="Round" StrokeEndLineCap="Round" Stroke="#FF4F8EFF" />'
                 for x, y, _ in SN)
nodes = spokes + f'<Ellipse Width="300" Height="300" Canvas.Left="{SC[0] - 150}" Canvas.Top="{SC[1] - 150}" Fill="#FF2D78FF" Stroke="#FFE8FAFF" StrokeThickness="26" />' + "".join(
    f'<Ellipse Width="200" Height="200" Canvas.Left="{x - 100}" Canvas.Top="{y - 100}" Fill="{c}" Stroke="#FFE8FAFF" StrokeThickness="24" />' for x, y, c in SN)
small = f'''<!-- 16-32 px 简化字形：去掉厚度与特效，加粗连线与节点保证小尺寸可读。由 gen_icon_xaml.py 生成（勿手改）。 -->
<Grid Width="1024" Height="1024" xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation">
  <Border Width="944" Height="944" CornerRadius="210">
    <Border.Background>{grad([("#FF22397E", 0), ("#FF0C1842", 1)], "0.2,0", "0.8,1")}</Border.Background>
    <Canvas Width="944" Height="944">
      {nodes}
    </Canvas>
  </Border>
</Grid>
'''

(out / "AppIcon.xaml").write_text(full, encoding="utf-8")
(out / "AppIcon-small.xaml").write_text(small, encoding="utf-8")
print("ok")
