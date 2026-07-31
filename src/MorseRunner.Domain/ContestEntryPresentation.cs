namespace MorseRunner.Domain;

/// <summary>
/// Describes the received-exchange inputs presented to an operator. The
/// simulation still receives the four canonical entry values; this maps those
/// values to the compact, contest-specific layout used by MorseRunner CE.
/// </summary>
public sealed record ContestEntryField(
    EntryFocusTarget Target,
    string Label);

public sealed record ContestEntryPresentation(
    IReadOnlyList<ContestEntryField> Fields)
{
    public static ContestEntryPresentation For(ContestDefinition contest)
    {
        ArgumentNullException.ThrowIfNull(contest);

        if (String.Equals(contest.Id.Value, "scArrlSS", StringComparison.Ordinal))
        {
            return new([new(EntryFocusTarget.Exchange2, "Nr Prec CK Sect")]);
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
                new(EntryFocusTarget.Rst, FieldLabel("etRST", String.Empty)),
                new(secondTarget, FieldLabel(contest.ExchangeType2, contest.ExchangeCaption2)),
            ]);
        }

        return new(
        [
            new(EntryFocusTarget.Exchange1, FieldLabel(contest.ExchangeType1, contest.ExchangeCaption1)),
            new(EntryFocusTarget.Exchange2, FieldLabel(contest.ExchangeType2, contest.ExchangeCaption2)),
        ]);
    }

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
}
