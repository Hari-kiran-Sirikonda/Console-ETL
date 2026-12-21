using System.Text.Json;

namespace SqlAgentManager;

internal sealed record CopyCheckpoint(int NextOffset);

internal static class CopyCheckpointService
{
    private static readonly string CheckpointPath =
        Path.Combine(AppContext.BaseDirectory, "copy-checkpoint.json");

    public static CopyCheckpoint Load()
    {
        if (!File.Exists(CheckpointPath))
            return new CopyCheckpoint(0);

        string content = File.ReadAllText(CheckpointPath);
        CopyCheckpoint? checkpoint = JsonSerializer.Deserialize<CopyCheckpoint>(content);
        if (checkpoint is null || checkpoint.NextOffset < 0)
            throw new InvalidOperationException($"Checkpoint file is invalid: {CheckpointPath}");

        return checkpoint;
    }

    public static void Save(CopyCheckpoint checkpoint)
    {
        string temporaryPath = CheckpointPath + ".tmp";
        string content = JsonSerializer.Serialize(checkpoint, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(temporaryPath, content);
        File.Move(temporaryPath, CheckpointPath, overwrite: true);
    }

    public static void Delete()
    {
        if (File.Exists(CheckpointPath))
            File.Delete(CheckpointPath);
    }
}
