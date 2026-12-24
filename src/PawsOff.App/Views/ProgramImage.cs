using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PawsOff.App.ViewModels;

namespace PawsOff.App.Views;

/// <summary>Значок программы из её exe. Пока он не прочитан или его нет, стоит свой рисунок: лапа в окошке или ключ.</summary>
public sealed class ProgramImage : FrameworkElement
{
    private const int Pixels = 64;

    // Рисунки из design/programs-4.html, поле 20×20.
    private static readonly Geometry NoProgram = Parse("M5 2 H15 A3 3 0 0 1 18 5 V15 A3 3 0 0 1 15 18 H5 A3 3 0 0 1 2 15 V5 A3 3 0 0 1 5 2 Z M3.5 6 V15 A1.5 1.5 0 0 0 5 16.5 H15 A1.5 1.5 0 0 0 16.5 15 V6 Z M6.5 16.5 C6.5 14.8 8 13.8 10 13.8 C12 13.8 13.5 14.8 13.5 16.5 Z M10 7.5 C10.9 7.5 11.1 8.6 11 10 C10.9 11.6 10.7 12.6 10 12.6 C9.3 12.6 9.1 11.6 9 10 C8.9 8.6 9.1 7.5 10 7.5 Z M6.6 9.2 C7.4 9 8 10 8.3 11.2 C8.5 12.3 8.5 13 8 13.1 C7.4 13.3 6.9 12.6 6.4 11.6 C5.9 10.5 5.8 9.4 6.6 9.2 Z M13.4 9.2 C12.6 9 12 10 11.7 11.2 C11.5 12.3 11.5 13 12 13.1 C12.6 13.3 13.1 12.6 13.6 11.6 C14.1 10.5 14.2 9.4 13.4 9.2 Z");
    private static readonly Geometry NoKey = Parse("M5.5 2 H12 L17 7 V15.5 A2.5 2.5 0 0 1 14.5 18 H5.5 A2.5 2.5 0 0 1 3 15.5 V4.5 A2.5 2.5 0 0 1 5.5 2 Z M5.5 3.5 A1 1 0 0 0 4.5 4.5 V15.5 A1 1 0 0 0 5.5 16.5 H14.5 A1 1 0 0 0 15.5 15.5 V7.7 L11.3 3.5 Z M9.3 10.3 A2.4 2.4 0 1 1 10.7 10.3 V12 H12.4 V13 H10.7 V14 H12.4 V15 H9.3 Z M9 8 A1 1 0 1 0 11 8 A1 1 0 1 0 9 8 Z");

    private static readonly ConcurrentDictionary<string, ImageSource?> Known = new(StringComparer.OrdinalIgnoreCase);

    public static readonly DependencyProperty IconProperty = DependencyProperty.Register(nameof(Icon), typeof(ProgramIcon), typeof(ProgramImage),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, (o, _) => ((ProgramImage)o).Find()));

    public static readonly DependencyProperty FillProperty = DependencyProperty.Register(nameof(Fill), typeof(Brush), typeof(ProgramImage),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    private ImageSource? _image;

    public ProgramIcon? Icon { get => (ProgramIcon?)GetValue(IconProperty); set => SetValue(IconProperty, value); }
    public Brush? Fill { get => (Brush?)GetValue(FillProperty); set => SetValue(FillProperty, value); }

    public ProgramImage()
    {
        SetResourceReference(FillProperty, "Look.Text2");
        RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.HighQuality);
    }

    private static Geometry Parse(string data)
    {
        var geometry = Geometry.Parse(data);
        geometry.Freeze();
        return geometry;
    }

    private async void Find()
    {
        _image = null;
        // По сетевому пути не ходим: Windows отдала бы чужому серверу хеш пароля.
        if (Icon?.Exe is not { } exe || exe.StartsWith(@"\\", StringComparison.Ordinal))
            return;
        if (!Known.TryGetValue(exe, out var image))
        {
            image = await Task.Run(() => Known.GetOrAdd(exe, Read));
            if (Icon?.Exe != exe)
                return;
        }

        _image = image;
        InvalidateVisual();
    }

    private static ImageSource? Read(string exe)
    {
        var handles = new IntPtr[1];
        if (PrivateExtractIcons(exe, 0, Pixels, Pixels, handles, IntPtr.Zero, 1, 0) is 0 or uint.MaxValue || handles[0] == IntPtr.Zero)
            return null;
        try
        {
            var image = Imaging.CreateBitmapSourceFromHIcon(handles[0], Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            image.Freeze();
            return image;
        }
        catch (Exception ex) when (ex is COMException or ArgumentException)
        {
            return null;
        }
        finally
        {
            _ = DestroyIcon(handles[0]);
        }
    }

    protected override void OnRender(DrawingContext context)
    {
        if (_image is not null)
        {
            context.DrawImage(_image, new Rect(RenderSize));
            return;
        }

        if (Icon is null)
            return;
        context.PushTransform(new ScaleTransform(ActualWidth / 20, ActualHeight / 20));
        context.DrawGeometry(Fill, null, Icon.IsKey ? NoKey : NoProgram);
        context.Pop();
    }

    [DllImport("user32.dll", EntryPoint = "PrivateExtractIconsW", CharSet = CharSet.Unicode)]
    private static extern uint PrivateExtractIcons(string file, int index, int width, int height, IntPtr[] icons, IntPtr ids, uint count, uint flags);

    [DllImport("user32.dll")]
    private static extern int DestroyIcon(IntPtr icon);
}
