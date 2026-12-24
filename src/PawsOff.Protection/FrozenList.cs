using System.Text.Json;
using PawsOff.Core;

namespace PawsOff.Protection;

/// <param name="Sure">false: остановили на миг, чтобы разглядеть, и решить не успели.</param>
/// <param name="Tree">Сам процесс и его потомки, которых заморозили вместе с ним.</param>
internal sealed record FrozenRecord(int Pid, DateTimeOffset StartTime, DenialReason Reason, string? Detail, string ProgramId, string File, IReadOnlyList<ProcessKey> Tree, bool Sure);

/// <summary>
/// Кто сейчас заморожен. Нужен следующему стражу: приостановленный процесс переживает того, кто его приостановил,
/// и без списка его было бы не отпустить и не убрать в карантин.
/// </summary>
internal sealed class FrozenList(string? path)
{
    private readonly Lock _gate = new();
    private readonly Dictionary<ProcessKey, FrozenRecord> _all = [];

    public IReadOnlyList<FrozenRecord> Load()
    {
        lock (_gate)
        {
            try
            {
                if (path is not null && File.Exists(path))
                {
                    foreach (var record in JsonSerializer.Deserialize<FrozenRecord[]>(File.ReadAllBytes(path)) ?? [])
                        _all[new(record.Pid, record.StartTime)] = record;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                // Не прочитался: они останутся стоять, отпустить их сможет только перезагрузка.
            }

            return [.. _all.Values];
        }
    }

    public void Set(FrozenRecord record)
    {
        lock (_gate)
        {
            _all[new(record.Pid, record.StartTime)] = record;
            Write();
        }
    }

    public void Remove(ProcessKey key)
    {
        lock (_gate)
        {
            if (_all.Remove(key))
                Write();
        }
    }

    private void Write()
    {
        if (path is null)
            return;
        try
        {
            File.WriteAllBytes(path + ".tmp", JsonSerializer.SerializeToUtf8Bytes(_all.Values.ToArray()));
            File.Move(path + ".tmp", path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Диск полон: заморозка важнее списка.
        }
    }
}
