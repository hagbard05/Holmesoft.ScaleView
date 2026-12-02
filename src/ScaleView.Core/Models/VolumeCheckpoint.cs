namespace ScaleView.Core.Models;

public sealed record VolumeCheckpoint(char DriveLetter, ulong JournalId, long NextUsn, long LowestValidUsn);
