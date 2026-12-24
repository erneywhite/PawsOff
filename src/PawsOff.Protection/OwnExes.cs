namespace PawsOff.Protection;

/// <summary>Наши программы. Пока они без подписи, узнаём их по пути: писать в эту папку может только администратор.</summary>
public static class OwnExes
{
    public static IReadOnlyList<string> In(string root) =>
        [Path.Combine(root, "PawsOff.App.exe"), Path.Combine(root, "PawsOff.Service.exe"), Path.Combine(root, "Guard", "PawsOff.Guard.exe")];
}
