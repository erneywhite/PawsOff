# Собирает .ico из SVG с квадратным полем: метку для папок и значки программы. Для размера N берёт рисунок-N.svg, если он лежит рядом, иначе сам рисунок.
# powershell -STA -File tools\badge.ps1 design\badge\variant-1.svg assets\PawsOff.Badge.ico
param([string]$svg,[string]$out)
Add-Type -AssemblyName PresentationCore,WindowsBase
$inv=[Globalization.CultureInfo]::InvariantCulture
function Num($t,$d=0){ if($t){ [double]::Parse($t,$inv) }else{ $d } }
function Matrix($t){
  $m=[Windows.Media.Matrix]::Identity
  foreach($x in [regex]::Matches("$t",'(\w+)\(([^)]*)\)')){
    $a=@($x.Groups[2].Value -split '[ ,]+' | % { Num $_ })
    switch($x.Groups[1].Value){
      'translate' { $m.TranslatePrepend($a[0],$(if($a.Count -gt 1){$a[1]}else{0})) }
      'scale' { $m.ScalePrepend($a[0],$(if($a.Count -gt 1){$a[1]}else{$a[0]})) }
      default { throw "Не умею: $($x.Value)" }
    }
  }
  $m
}
function Brush($c){ if($c -and $c -ne 'none'){ [Windows.Media.BrushConverter]::new().ConvertFromString($c) } }
function Draw($c,$node,$style){
  $s=$style.Clone(); foreach($k in 'fill','stroke','stroke-width'){ if($node.HasAttribute($k)){ $s[$k]=$node.GetAttribute($k) } }
  $c.PushTransform([Windows.Media.MatrixTransform]::new((Matrix $node.GetAttribute('transform'))))
  $g=switch($node.LocalName){
    'path' { [Windows.Media.Geometry]::Parse($node.d) }
    'rect' { $r=Num $node.rx; [Windows.Media.RectangleGeometry]::new([Windows.Rect]::new((Num $node.x),(Num $node.y),(Num $node.width),(Num $node.height)),$r,$r) }
    { $_ -in 'g','svg' } { }
    default { throw "Не умею: $_" }
  }
  if($g){
    $pen=$null; if($b=Brush $s['stroke']){ $pen=[Windows.Media.Pen]::new($b,(Num $s['stroke-width'] 1)); $pen.LineJoin='Round' }
    $c.DrawGeometry((Brush $s['fill']),$pen,$g)
  }
  foreach($n in $node.ChildNodes){ if($n -is [Xml.XmlElement]){ Draw $c $n $s } }
  $c.Pop()
}
$images=foreach($size in 16,20,24,32,40,48,64,96,128,256){
  $own=$svg -replace '\.svg$',"-$size.svg"
  [xml]$doc=Get-Content $(if(Test-Path $own){$own}else{$svg}) -Raw -Encoding UTF8
  $field=Num (($doc.DocumentElement.viewBox -split " ")[2])
  $v=[Windows.Media.DrawingVisual]::new(); $c=$v.RenderOpen(); $c.PushTransform([Windows.Media.ScaleTransform]::new($size/$field,$size/$field))
  Draw $c $doc.DocumentElement @{fill='#000000'}
  $c.Pop(); $c.Close()
  $b=[Windows.Media.Imaging.RenderTargetBitmap]::new($size,$size,96,96,[Windows.Media.PixelFormats]::Pbgra32); $b.Render($v)
  $e=[Windows.Media.Imaging.PngBitmapEncoder]::new(); $e.Frames.Add([Windows.Media.Imaging.BitmapFrame]::Create($b)); $m=[IO.MemoryStream]::new(); $e.Save($m); ,@($size,$m.ToArray())
}
$w=[IO.BinaryWriter]::new([IO.File]::Create($out)); $w.Write([uint16]0);$w.Write([uint16]1);$w.Write([uint16]$images.Count); $at=6+16*$images.Count
foreach($i in $images){ $w.Write([byte]($i[0]%256));$w.Write([byte]($i[0]%256));$w.Write([uint16]0);$w.Write([uint16]1);$w.Write([uint16]32);$w.Write([uint32]$i[1].Length);$w.Write([uint32]$at); $at+=$i[1].Length }
foreach($i in $images){ $w.Write([byte[]]$i[1]) }; $w.Close()
