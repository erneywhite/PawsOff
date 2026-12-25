namespace PawsOff.Core;

public enum PinActionKind { Pause, Skip, Trust, Decoys, Clear }

/// <summary>На что именно человек дал согласие своим PIN. Ничего другого этот PIN не разрешает.</summary>
/// <param name="Ids">Программы, о которых речь.</param>
/// <param name="Hashes">Плагины, которые человек признал своими.</param>
public sealed record PinAction(PinActionKind Kind, IReadOnlyList<string> Ids, IReadOnlyList<string> Hashes)
{
    public static PinAction Pause { get; } = new(PinActionKind.Pause, [], []);
    /// <summary>Убрать приманки.</summary>
    public static PinAction Decoys { get; } = new(PinActionKind.Decoys, [], []);
    public static PinAction Skip(params IReadOnlyList<string> ids) => new(PinActionKind.Skip, ids, []);
    public static PinAction Trust(string id, IReadOnlyList<string> hashes) => new(PinActionKind.Trust, [id], hashes);

    /// <summary>Стереть данные, которые программе больше не нужны.</summary>
    public static PinAction Clear(string id) => new(PinActionKind.Clear, [id], []);

    public bool Covers(PinAction other) => Kind == other.Kind && other.Ids.All(Ids.Contains) && other.Hashes.All(Hashes.Contains)
        && (Kind is PinActionKind.Pause or PinActionKind.Decoys || other.Ids.Count > 0);
}
