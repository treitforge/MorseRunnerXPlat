using System.Globalization;

namespace MorseRunner.App.ViewModels;

public sealed record ScoreWindowViewModel(
    int Score,
    int QsoCount,
    int QsoRatePerHour,
    int HighScore,
    string Contest,
    string Elapsed,
    IReadOnlyList<QsoLogEntryViewModel>? qsoEntries = null)
{
    public IReadOnlyList<QsoLogEntryViewModel> Qsos { get; } = qsoEntries ?? [];

    public int VerifiedQsoCount => Qsos.Count(
        qso => !qso.AwaitingStationConfirmation
            && !qso.IsDuplicate
            && String.IsNullOrWhiteSpace(qso.ErrorText));

    public string ScoreString =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"{Contest} | {QsoCount} QSOs | {Score} points | {Elapsed}");

    public string RateString =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"{QsoRatePerHour} QSOs/hour");

    public string HighScoreString =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"{HighScore} points");
}
