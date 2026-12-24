param([string]$out,[string]$edge='#FFFFFF')
# Значок в угол папки: плитка с лапой из assets\icon.svg. Папка тоже жёлтая, поэтому вокруг плитки обводка.
Add-Type -AssemblyName PresentationCore,WindowsBase
[xml]$svg=Get-Content (Join-Path $PWD 'assets\icon.svg') -Raw
$paths=@($svg.svg.g[1].g.path)+@($svg.svg.g[1].path)
function Shape($p){ $g=[Windows.Media.Geometry]::Parse($p.d).Clone(); if($p.transform -match 'translate\((-?[\d.]+) (-?[\d.]+)\)'){ $g.Transform=[Windows.Media.TranslateTransform]::new([double]$matches[1],[double]$matches[2]) }; $g }
$gold=[Windows.Media.SolidColorBrush]::new([Windows.Media.Color]::FromRgb(255,195,26)); $dark=[Windows.Media.SolidColorBrush]::new([Windows.Media.Color]::FromRgb(36,35,38))
$images=foreach($s in 16,20,24,32,40,48,64,96,128,256){
  $d=if($s -le 24){$s*.625}elseif($s -le 48){$s*.54}else{$s*.46}; $d=[Math]::Round($d); $x=$s-$d; $y=$s-$d-[Math]::Round($s*.03)
  $v=[Windows.Media.DrawingVisual]::new(); $c=$v.RenderOpen()
  $line=[Math]::Max(1,[Math]::Round($s*.02)); $i=$d-2*$line
  $c.DrawRoundedRectangle([Windows.Media.BrushConverter]::new().ConvertFromString($edge),$null,[Windows.Rect]::new($x,$y,$d,$d),$d*.2,$d*.2)
  $c.DrawRoundedRectangle($gold,$null,[Windows.Rect]::new($x+$line,$y+$line,$i,$i),$i*.16,$i*.16)
  $k=$i/$(if($s -le 24){375}else{409})
  $c.PushTransform([Windows.Media.MatrixTransform]::new($k,0,0,$k,$x+$d/2-225*$k,$y+$d/2-221*$k))
  foreach($p in $paths[0..5]){ $c.DrawGeometry($dark,$null,(Shape $p)) }
  if($s -ge 32){ $h=[Windows.Media.Geometry]::Parse($paths[6].d).Clone(); $h.Transform=[Windows.Media.TranslateTransform]::new(225,291); $c.DrawGeometry($gold,$null,$h) }
  $c.Pop(); $c.Close()
  $b=[Windows.Media.Imaging.RenderTargetBitmap]::new($s,$s,96,96,[Windows.Media.PixelFormats]::Pbgra32); $b.Render($v)
  $e=[Windows.Media.Imaging.PngBitmapEncoder]::new(); $e.Frames.Add([Windows.Media.Imaging.BitmapFrame]::Create($b)); $m=[IO.MemoryStream]::new(); $e.Save($m); ,@($s,$m.ToArray())
}
$w=[IO.BinaryWriter]::new([IO.File]::Create($out)); $w.Write([uint16]0);$w.Write([uint16]1);$w.Write([uint16]$images.Count); $at=6+16*$images.Count
foreach($i in $images){ $w.Write([byte]($i[0]%256));$w.Write([byte]($i[0]%256));$w.Write([uint16]0);$w.Write([uint16]1);$w.Write([uint16]32);$w.Write([uint32]$i[1].Length);$w.Write([uint32]$at); $at+=$i[1].Length }
foreach($i in $images){ $w.Write([byte[]]$i[1]) }; $w.Close(); "$($images.Count) размеров"
