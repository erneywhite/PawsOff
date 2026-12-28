using PawsOff.Core;

namespace PawsOff.App.Backend;

/// <param name="Outcome">null, если до карантина не дошло: PIN не подошёл или страж не ответил.</param>
public sealed record QuarantineResult(PinResult Pin, QuarantineOutcome? Outcome = null);

/// <summary>Карантин. Держит его страж, и окно говорит с ним напрямую.</summary>
public interface IQuarantineClient
{
    /// <summary>null: связи со стражем нет, и что в карантине, неизвестно.</summary>
    event Action<IReadOnlyList<QuarantinedFile>?>? QuarantineChanged;

    /// <param name="folder">null: туда, где файл лежал.</param>
    /// <param name="calm">Больше не замораживать программу с таким содержимым.</param>
    Task<QuarantineResult> ReturnFileAsync(string pin, string id, string? folder, bool calm);
    Task<QuarantineResult> DeleteFileAsync(string id);
}
