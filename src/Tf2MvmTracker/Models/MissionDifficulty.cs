namespace Tf2MvmTracker.Models;

public enum MissionDifficulty { None, Normal, Intermediate, Advanced, Expert, Master, Click }

public sealed record ParsedMission(string DisplayName, string CleanTitle, MissionDifficulty Difficulty, string DifficultyLabel);
