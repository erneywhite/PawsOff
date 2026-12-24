namespace PawsOff.Core;

public sealed record DecoySpot(string Id, string Path);

/// <summary>Приманка ушла сама, потому что на её место начали писать: первую попытку пришлось отклонить.</summary>
/// <param name="By">Кто писал; null, если узнать не успели.</param>
public sealed record DecoyLeft(string Id, DateTimeOffset At, string? By = null);

/// <summary>Что окну надо знать о приманках.</summary>
public sealed record DecoyInfo(bool On, IReadOnlyList<DecoySpot> Spots, DecoyLeft? Left = null)
{
    public static DecoyInfo None { get; } = new(false, []);

    public bool Same(DecoyInfo other) => On == other.On && Left == other.Left && Spots.SequenceEqual(other.Spots);
}
