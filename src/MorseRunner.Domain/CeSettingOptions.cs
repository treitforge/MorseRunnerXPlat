namespace MorseRunner.Domain;

/// <summary>
/// The operator-selectable values exposed by Morse Runner Community Edition.
/// Keeping these values shared prevents desktop and terminal preferences from
/// creating sessions CE cannot represent.
/// </summary>
public static class CeSettingOptions
{
    public static IReadOnlyList<int> DurationMinutes { get; } =
        [5, 10, 15, 30, 60, 90, 120];

    public static IReadOnlyList<int> ReceiveSpeedOffsets { get; } =
        [0, 1, 2, 4, 6, 8, 10];

    public static IReadOnlyList<int> PitchHz { get; } =
        [300, 350, 400, 450, 500, 550, 600, 650, 700, 750, 800, 850, 900];

    public static IReadOnlyList<int> BandwidthHz { get; } =
        [100, 150, 200, 250, 300, 350, 400, 450, 500, 550, 600];

    public static IReadOnlyList<double> MonitorLevelDb { get; } =
        [-60d, -40d, -20d, 0d];

    public static int NormalizeDurationMinutes(int value) =>
        Normalize(value, DurationMinutes);

    public static int NormalizeReceiveSpeedOffset(int value) =>
        Normalize(value, ReceiveSpeedOffsets);

    public static int NormalizePitchHz(int value) =>
        Normalize(value, PitchHz);

    public static int NormalizeBandwidthHz(int value) =>
        Normalize(value, BandwidthHz);

    public static double NormalizeMonitorLevelDb(double value) =>
        Normalize(value, MonitorLevelDb);

    private static int Normalize(int value, IReadOnlyList<int> values)
    {
        int nearest = values[0];
        int nearestDistance = Math.Abs(value - nearest);
        for (int index = 1; index < values.Count; index++)
        {
            int candidate = values[index];
            int distance = Math.Abs(value - candidate);
            if (distance < nearestDistance)
            {
                nearest = candidate;
                nearestDistance = distance;
            }
        }

        return nearest;
    }

    private static double Normalize(double value, IReadOnlyList<double> values)
    {
        double nearest = values[0];
        double nearestDistance = Math.Abs(value - nearest);
        for (int index = 1; index < values.Count; index++)
        {
            double candidate = values[index];
            double distance = Math.Abs(value - candidate);
            if (distance < nearestDistance)
            {
                nearest = candidate;
                nearestDistance = distance;
            }
        }

        return nearest;
    }
}
