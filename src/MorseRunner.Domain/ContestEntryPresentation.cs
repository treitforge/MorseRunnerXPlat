namespace MorseRunner.Domain;

/// <summary>
/// Describes the received-exchange inputs presented to an operator. The
/// simulation still receives the four canonical entry values; this maps those
/// values to the compact, contest-specific layout used by MorseRunner CE.
/// </summary>
public sealed record ContestEntryField(
    EntryFocusTarget Target,
    string Label,
    int MaximumLength);

public sealed record ContestEntryPresentation(
    IReadOnlyList<ContestEntryField> Fields)
{
    public static ContestEntryPresentation For(ContestDefinition contest)
    {
        ArgumentNullException.ThrowIfNull(contest);

        if (String.Equals(contest.Id.Value, "scArrlSS", StringComparison.Ordinal))
        {
            return new(
            [
                new(
                    EntryFocusTarget.Exchange2,
                    "Nr Prec CK Sect",
                    GetFieldMaximumLength("etSSCheckSection")),
            ]);
        }

        if (String.Equals(contest.ExchangeType1, "etRST", StringComparison.Ordinal))
        {
            EntryFocusTarget secondTarget = String.Equals(
                contest.ExchangeType2,
                "etSerialNr",
                StringComparison.Ordinal)
                ? EntryFocusTarget.Exchange1
                : EntryFocusTarget.Exchange2;
            return new(
            [
                new(
                    EntryFocusTarget.Rst,
                    FieldLabel("etRST", String.Empty),
                    GetFieldMaximumLength("etRST")),
                new(
                    secondTarget,
                    FieldLabel(contest.ExchangeType2, contest.ExchangeCaption2),
                    GetFieldMaximumLength(contest.ExchangeType2)),
            ]);
        }

        return new(
        [
            new(
                EntryFocusTarget.Exchange1,
                FieldLabel(contest.ExchangeType1, contest.ExchangeCaption1),
                GetFieldMaximumLength(contest.ExchangeType1)),
            new(
                EntryFocusTarget.Exchange2,
                FieldLabel(contest.ExchangeType2, contest.ExchangeCaption2),
                GetFieldMaximumLength(contest.ExchangeType2)),
        ]);
    }

    public const int CallsignMaximumLength = 12;

    public static string FieldLabel(string exchangeType, string caption)
    {
        // CE's received-entry captions come from the field definition, rather
        // than the contest's sent-exchange hint. Generic received fields are
        // therefore always shown as "Exch" (including IARU HF and SST).
        if (String.Equals(exchangeType, "etGenericField", StringComparison.Ordinal))
        {
            return "Exch";
        }

        if (!String.IsNullOrWhiteSpace(caption))
        {
            return caption;
        }

        return exchangeType switch
        {
            "etRST" => "RST",
            "etFdClass" => "Class",
            "etArrlSection" => "Section",
            "etOpName" => "Name",
            "etNaQpExch2" or "etNaQpNonNaExch2" => "State",
            "etSSNrPrecedence" => "Nr Prec",
            "etSSCheckSection" => "Nr Prec CK Sect",
            "etSerialNr" => "Nr.",
            "etCqZone" => "CQ-Zone",
            "etStateProv" => "State/Prov",
            "etItuZone" => "Zone",
            "etAge" => "Age",
            "etPower" => "Power",
            "etJaPref" or "etJaCity" => "Number",
            "etGenericField" => "Exch",
            _ => "Exch",
        };
    }

    /// <summary>
    /// Applies CE's per-field received-exchange input rule. In particular,
    /// cut-number substitutions belong only to numeric fields, never to a
    /// state, section, name, or other textual exchange.
    /// </summary>
    public static bool TryNormalizeReceivedInput(
        ContestDefinition contest,
        RunModeId runMode,
        EntryFocusTarget target,
        char input,
        out char normalized)
    {
        ArgumentNullException.ThrowIfNull(contest);
        normalized = Char.ToUpperInvariant(input);

        if (target == EntryFocusTarget.Call)
        {
            return Char.IsAsciiLetterOrDigit(normalized)
                || normalized is '/' or '?';
        }

        string? exchangeType = GetExchangeType(contest, target);
        if (exchangeType is null)
        {
            return false;
        }

        bool useCutNumbers = !String.Equals(
            runMode.Value,
            "rmHst",
            StringComparison.Ordinal);
        return exchangeType switch
        {
            "etRST" => TryNormalizeNumeric(
                normalized,
                useCutNumbers,
                mapEToFive: true,
                mapOToZero: false,
                out normalized),
            "etSerialNr" or "etItuZone" or "etAge" =>
                TryNormalizeNumeric(
                normalized,
                useCutNumbers,
                mapEToFive: false,
                mapOToZero: false,
                out normalized),
            "etCqZone" => TryNormalizeNumeric(
                normalized,
                useCutNumbers,
                mapEToFive: false,
                mapOToZero: true,
                out normalized),
            "etOpName" or "etArrlSection" or "etStateProv" =>
                Char.IsAsciiLetter(normalized),
            "etFdClass" => Char.IsAsciiDigit(normalized)
                || normalized is >= 'A' and <= 'F' or 'X',
            "etGenericField" => Char.IsAsciiLetterOrDigit(normalized),
            "etPower" => Char.IsAsciiDigit(normalized)
                || normalized is 'K' or 'W' or 'A' or 'N' or 'O' or 'T',
            "etNaQpExch2" or "etNaQpNonNaExch2" =>
                Char.IsAsciiLetterOrDigit(normalized) || normalized == '/',
            "etJaPref" or "etJaCity" => Char.IsAsciiDigit(normalized)
                || normalized is 'L' or 'M' or 'H' or 'P',
            "etSSCheckSection" => Char.IsAsciiLetterOrDigit(normalized)
                || normalized is '/' or ' ',
            _ => false,
        };
    }

    public static int GetMaximumLength(
        ContestDefinition contest,
        EntryFocusTarget target) => target == EntryFocusTarget.Call
            ? CallsignMaximumLength
            : GetExchangeType(contest, target) is string exchangeType
                ? GetFieldMaximumLength(exchangeType)
                : 0;

    private static string? GetExchangeType(
        ContestDefinition contest,
        EntryFocusTarget target)
    {
        foreach (ContestEntryField field in For(contest).Fields)
        {
            if (field.Target != target)
            {
                continue;
            }

            if (target == EntryFocusTarget.Rst)
            {
                return "etRST";
            }

            if (target == EntryFocusTarget.Exchange1
                && !String.Equals(
                    contest.ExchangeType1,
                    "etRST",
                    StringComparison.Ordinal))
            {
                return contest.ExchangeType1;
            }

            return contest.ExchangeType2;
        }

        return null;
    }

    private static bool TryNormalizeNumeric(
        char input,
        bool useCutNumbers,
        bool mapEToFive,
        bool mapOToZero,
        out char normalized)
    {
        normalized = input;
        if (useCutNumbers)
        {
            normalized = input switch
            {
                'A' => '1',
                'E' when mapEToFive => '5',
                'N' => '9',
                'T' => '0',
                'O' when mapOToZero => '0',
                _ => input,
            };
        }

        return Char.IsAsciiDigit(normalized);
    }

    private static int GetFieldMaximumLength(string exchangeType) =>
        exchangeType switch
        {
            "etRST" => 3,
            "etOpName" => 10,
            "etFdClass" => 3,
            "etSSNrPrecedence" => 4,
            "etSerialNr" => 4,
            "etGenericField" => 12,
            "etArrlSection" => 3,
            "etStateProv" => 6,
            "etCqZone" => 2,
            "etItuZone" => 4,
            "etAge" => 2,
            "etPower" => 4,
            "etJaPref" => 4,
            "etJaCity" => 7,
            "etNaQpExch2" or "etNaQpNonNaExch2" => 6,
            "etSSCheckSection" => 32,
            _ => 12,
        };
}
