using System.Globalization;
using System.Text;
using MorseRunner.Domain;

namespace MorseRunner.Tui;

public static class TuiRenderer
{
    private const int StandardMinimumWidth = 70;
    private const int StandardMinimumHeight = 22;

    public static string Render(
        TuiState state,
        int width,
        int height,
        bool useColor = false)
    {
        ArgumentNullException.ThrowIfNull(state);
        width = Math.Max(1, width);
        height = Math.Max(1, height);

        var canvas = new TerminalCanvas(width, height);
        if (state.View == TuiView.Help)
        {
            RenderHelp(canvas);
        }
        else if (state.View == TuiView.Settings)
        {
            RenderSettings(state, canvas);
        }
        else if (state.View == TuiView.Results)
        {
            RenderResults(state, canvas);
        }
        else if (state.View == TuiView.Diagnostics)
        {
            RenderDiagnostics(state, canvas);
        }
        else if (width < StandardMinimumWidth
            || height < StandardMinimumHeight)
        {
            RenderCompact(state, canvas);
        }
        else
        {
            RenderStandard(state, canvas);
        }

        return canvas.Render(useColor);
    }

    public static (int Row, int Column)? GetInputCursor(
        TuiState state,
        int width,
        int height)
    {
        ArgumentNullException.ThrowIfNull(state);
        width = Math.Max(1, width);
        height = Math.Max(1, height);

        if (state.View != TuiView.Operator)
        {
            return null;
        }

        if (width < StandardMinimumWidth || height < StandardMinimumHeight)
        {
            if (height < 8 || state.ActiveField != 0)
            {
                return null;
            }

            int compactOffset = Math.Min(
                state.Call.Length,
                Math.Max(0, width - 2));
            return (Row: 4, Column: Math.Min(width - 1, 1 + compactOffset));
        }

        IReadOnlyList<int> fields = state.VisibleEntryFields;
        int visibleIndex = -1;
        for (int index = 0; index < fields.Count; index++)
        {
            if (fields[index] == state.ActiveField)
            {
                visibleIndex = index;
                break;
            }
        }

        if (visibleIndex < 0)
        {
            return null;
        }

        int innerWidth = width - 2;
        int left = 1 + (visibleIndex * innerWidth / fields.Count);
        int right = 1 + ((visibleIndex + 1) * innerWidth / fields.Count);
        int valueWidth = Math.Max(1, right - left - 2);
        string value = state.Fields[state.ActiveField];
        int entryOffset = Math.Min(value.Length, Math.Max(0, valueWidth - 1));
        return (Row: 9, Column: left + 1 + entryOffset);
    }

    private static void RenderSettings(
        TuiState state,
        TerminalCanvas canvas)
    {
        canvas.DrawBox(
            0,
            0,
            canvas.Width - 1,
            canvas.Height - 1,
            " ADVANCED SETTINGS ");
        string[] values =
        [
            $"STATION CALL        {state.StationCall}",
            $"SENT EXCHANGE       {state.OperatorExchange}",
            $"WPM                 {state.WordsPerMinute}",
            $"PITCH               {state.PitchHz} Hz",
            $"BANDWIDTH           {state.BandwidthHz} Hz",
            $"ACTIVITY            {state.Activity}",
            $"MONITOR             {state.MonitorLevelDb:+0;-0;0} dB",
            $"RX BELOW            {state.ReceiveSpeedBelowWpm} WPM",
            $"RX ABOVE            {state.ReceiveSpeedAboveWpm} WPM",
            $"SERIAL RANGE        {SerialRangeName(state.SerialNumberRange)}",
            "CUSTOM MINIMUM      "
                + state.CustomSerialNumberMinimum.ToString(
                    $"D{state.CustomSerialNumberMinimumDigits}",
                    CultureInfo.InvariantCulture),
            "CUSTOM MAXIMUM      "
                + state.CustomSerialNumberExclusiveMaximum.ToString(
                    $"D{state.CustomSerialNumberMaximumDigits}",
                    CultureInfo.InvariantCulture),
            $"CUSTOM MIN DIGITS   {state.CustomSerialNumberMinimumDigits}",
            $"CUSTOM MAX DIGITS   {state.CustomSerialNumberMaximumDigits}",
            $"HST OPERATOR        {state.HstOperatorName}",
            $"SHOW CALLSIGN INFO  {OnOff(state.ShowCallsignInformation)}",
            $"QSK                 {OnOff(state.Qsk)}",
            $"QSB                 {OnOff(state.Qsb)}",
            $"QRM                 {OnOff(state.Qrm)}",
            $"QRN                 {OnOff(state.Qrn)}",
            $"FLUTTER             {OnOff(state.Flutter)}",
            $"LIDS                {OnOff(state.Lids)}",
            $"WAV RECORDING       "
                + (state.IsHosted
                    ? "HOST MANAGED"
                    : OnOff(state.RecordingEnabled)),
        ];
        int visibleRows = Math.Max(0, canvas.Height - 5);
        int start = Math.Clamp(
            state.SettingsIndex - visibleRows / 2,
            0,
            Math.Max(0, values.Length - visibleRows));
        for (int index = start;
            index < values.Length && index - start < visibleRows;
            index++)
        {
            bool selected = index == state.SettingsIndex;
            canvas.Write(
                2 + index - start,
                2,
                selected ? ">" : " ",
                selected ? CellStyle.Accent : CellStyle.Default);
            canvas.Write(
                2 + index - start,
                4,
                Fit(values[index], Math.Max(1, canvas.Width - 6)),
                selected ? CellStyle.Active : CellStyle.Value);
        }

        canvas.Write(
            canvas.Height - 2,
            2,
            "Up/Down select  Left/Right change  Type edits text",
            CellStyle.Muted);
        canvas.WriteRight(
            canvas.Height - 2,
            2,
            "Esc, Ctrl+S, or Alt+S returns",
            CellStyle.Muted);
    }

    private static void RenderResults(
        TuiState state,
        TerminalCanvas canvas)
    {
        canvas.DrawBox(
            0,
            0,
            canvas.Width - 1,
            canvas.Height - 1,
            " RESULTS ");
        SessionResult? result = state.Result;
        if (result is null)
        {
            canvas.Write(
                3,
                3,
                "No completed result is available.",
                CellStyle.Warning);
        }
        else
        {
            canvas.Write(
                2,
                3,
                $"CONTEST    {result.ContestId.Value}",
                CellStyle.Value);
            canvas.Write(
                4,
                3,
                $"SCORE      {result.Score}",
                CellStyle.Accent);
            canvas.Write(
                5,
                3,
                $"QSOS       {result.QsoCount}",
                CellStyle.Value);
            canvas.Write(
                6,
                3,
                $"QSO RATE   {result.QsoRatePerHour} / hour",
                CellStyle.Good);
            canvas.Write(
                7,
                3,
                $"ELAPSED    {result.ElapsedSimulationTime:mm\\:ss\\.fff}",
                CellStyle.Value);
            string highScore = state.PersonalHighScore is null
                ? "No personal high score recorded."
                : $"PERSONAL HIGH SCORE  {state.PersonalHighScore.Score}"
                    + $" ({state.PersonalHighScore.QsoCount} QSOs, "
                    + $"{state.PersonalHighScore.QsoRatePerHour}/hour)";
            canvas.Write(
                9,
                3,
                Fit(highScore, Math.Max(1, canvas.Width - 6)),
                CellStyle.Accent);
        }

        canvas.Write(
            Math.Min(12, canvas.Height - 4),
            3,
            Fit(
                $"LAST EXPORT  {state.LastExportPath ?? "none"}",
                Math.Max(1, canvas.Width - 6)),
            CellStyle.Muted);
        canvas.Write(
            Math.Min(13, canvas.Height - 3),
            3,
            Fit(
                $"LAST WAV     {state.LastRecordingPath ?? "none"}",
                Math.Max(1, canvas.Width - 6)),
            CellStyle.Muted);
        canvas.Write(
            canvas.Height - 2,
            2,
            "Ctrl+E JSON  Ctrl+Shift+E Cabrillo  Ctrl+O open WAV",
            CellStyle.Muted);
        canvas.WriteRight(
            canvas.Height - 2,
            2,
            "Ctrl+T returns",
            CellStyle.Muted);
    }

    private static void RenderDiagnostics(
        TuiState state,
        TerminalCanvas canvas)
    {
        canvas.DrawBox(
            0,
            0,
            canvas.Width - 1,
            canvas.Height - 1,
            " DIAGNOSTICS ");
        SessionSnapshot? snapshot = state.Snapshot;
        string[] lines =
        [
            $"CONNECTION  {state.ConnectionStatus}",
            $"ENGINE      {state.EngineDiagnostic}",
            $"SESSION     {snapshot?.State.ToString() ?? "not started"}",
            $"SEED        {StateSeed(state, snapshot)}",
            $"REVISION    {snapshot?.Revision ?? 0}",
            $"BLOCK       {snapshot?.SimulationBlock ?? 0}",
            $"AUDIO       {AudioState(snapshot)}",
            $"QUEUED      {snapshot?.AudioQueuedBlocks ?? 0}",
            $"UNDERRUNS   {snapshot?.AudioUnderrunCount ?? 0}",
            $"DROPS       {snapshot?.AudioDroppedBlockCount ?? 0}",
            $"STATUS      {state.Status}",
        ];
        for (int index = 0;
            index < lines.Length && index + 2 < canvas.Height - 2;
            index++)
        {
            canvas.Write(
                index + 2,
                2,
                Fit(lines[index], Math.Max(1, canvas.Width - 4)),
                index == 0 ? CellStyle.Accent : CellStyle.Value);
        }

        canvas.Write(
            canvas.Height - 2,
            2,
            "Ctrl+G returns  ? keyboard help  Ctrl+Q quits",
            CellStyle.Muted);
    }

    private static void RenderStandard(
        TuiState state,
        TerminalCanvas canvas)
    {
        SessionSnapshot? snapshot = state.Snapshot;
        RenderHeader(state, snapshot, canvas);
        RenderSessionSetup(state, canvas);
        RenderEntry(state, canvas);
        RenderActions(canvas);

        int statusTop = canvas.Height - 4;
        RenderLog(state, canvas, top: 16, bottom: statusTop - 1);
        RenderStatus(state, snapshot, canvas, statusTop);
    }

    private static void RenderHeader(
        TuiState state,
        SessionSnapshot? snapshot,
        TerminalCanvas canvas)
    {
        canvas.DrawBox(0, 0, canvas.Width - 1, 2, string.Empty);
        canvas.Write(1, 2, "MORSE RUNNER XPLAT", CellStyle.Title);
        canvas.Write(
            1,
            23,
            state.IsHosted ? "HOSTED" : "LOCAL",
            CellStyle.Muted);

        string session = snapshot is null
            ? "READY"
            : snapshot.State.ToString().ToUpperInvariant();
        CellStyle sessionStyle = snapshot?.State switch
        {
            SessionState.Running => CellStyle.Good,
            SessionState.Paused => CellStyle.Warning,
            SessionState.Faulted => CellStyle.Error,
            _ => CellStyle.Value,
        };
        string elapsed = snapshot?.ElapsedSimulationTime.ToString(
            @"mm\:ss\.fff",
            CultureInfo.InvariantCulture) ?? "00:00.000";
        string context =
            $"{state.Contest.DisplayName}  {RunModeName(state.RunMode)}";
        canvas.Write(1, 30, session, sessionStyle);
        if (canvas.Width >= 120)
        {
            canvas.Write(1, 43, context, CellStyle.Accent);
        }

        canvas.WriteRight(
            1,
            2,
            canvas.Width >= 120
                ? $"TIME {elapsed}  SCORE {snapshot?.Score ?? 0}  RATE "
                    + $"{snapshot?.QsoRatePerHour ?? 0}"
                : $"SCORE {snapshot?.Score ?? 0}  RATE "
                    + $"{snapshot?.QsoRatePerHour ?? 0}",
            CellStyle.Value);
    }

    private static void RenderSessionSetup(
        TuiState state,
        TerminalCanvas canvas)
    {
        canvas.DrawBox(0, 3, canvas.Width - 1, 6, " SESSION ");
        const int sessionColumnWidth = 27;
        const int sessionValueOffset = 10;
        WriteSessionField(
            canvas,
            4,
            2,
            sessionValueOffset,
            "CONTEST",
            state.Contest.DisplayName);
        WriteSessionField(
            canvas,
            4,
            2 + sessionColumnWidth,
            sessionValueOffset,
            "MODE",
            RunModeName(state.RunMode));
        WriteSessionField(
            canvas,
            4,
            2 + (2 * sessionColumnWidth),
            sessionValueOffset,
            "DURATION",
            DurationName(state.DurationMinutes));
        string setupHints = canvas.Width >= 145
            ? "Ctrl+Left/Right contest  Alt+Left/Right mode  Ctrl+D duration"
            : "Ctrl+Left/Right contest";
        canvas.WriteRight(4, 2, setupHints, CellStyle.Muted);

        canvas.Write(5, 2, "CONDITIONS", CellStyle.Border);
        int column = 2 + "CONDITIONS".Length + 2;
        column = WriteToggle(canvas, 5, column, "QSK", state.Qsk);
        column = WriteToggle(canvas, 5, column, "QSB", state.Qsb);
        column = WriteToggle(canvas, 5, column, "QRM", state.Qrm);
        column = WriteToggle(canvas, 5, column, "QRN", state.Qrn);
        column = WriteToggle(canvas, 5, column, "FLUTTER", state.Flutter);
        WriteToggle(canvas, 5, column, "LIDS", state.Lids);
        canvas.WriteRight(
            5,
            2,
            "Ctrl+1..6 toggle",
            CellStyle.Muted);
    }

    private static void WriteSessionField(
        TerminalCanvas canvas,
        int row,
        int column,
        int valueOffset,
        string label,
        string value)
    {
        canvas.Write(row, column, label, CellStyle.Border);
        canvas.Write(row, column + valueOffset, value, CellStyle.Value);
    }

    private static int WriteToggle(
        TerminalCanvas canvas,
        int row,
        int column,
        string label,
        bool enabled)
    {
        canvas.Write(
            row,
            column,
            $"{label} {(enabled ? "ON" : "off")}",
            enabled ? CellStyle.Good : CellStyle.Muted);
        return column + label.Length + 7;
    }

    private static void RenderEntry(TuiState state, TerminalCanvas canvas)
    {
        canvas.DrawBox(0, 7, canvas.Width - 1, 11, " QSO ENTRY ");
        int innerWidth = canvas.Width - 2;
        string[] values = state.Fields;
        IReadOnlyList<int> fields = state.VisibleEntryFields;
        for (int visibleIndex = 0; visibleIndex < fields.Count; visibleIndex++)
        {
            int field = fields[visibleIndex];
            int left = 1 + (visibleIndex * innerWidth / fields.Count);
            int right = 1 + ((visibleIndex + 1) * innerWidth / fields.Count);
            int valueWidth = Math.Max(1, right - left - 2);
            bool active = state.ActiveField == field;
            canvas.Write(
                8,
                left + 1,
                EntryFieldLabel(state, field),
                active ? CellStyle.Accent : CellStyle.Border);
            canvas.Write(
                9,
                left + 1,
                Fit(values[field], valueWidth),
                active ? CellStyle.Active : CellStyle.Value);
            if (visibleIndex > 0)
            {
                canvas.Write(8, left, "│", CellStyle.Border);
                canvas.Write(9, left, "│", CellStyle.Border);
                canvas.Write(10, left, "│", CellStyle.Border);
            }
        }

        canvas.Write(
            10,
            2,
            "Tab / Shift+Tab move fields",
            CellStyle.Muted);
        canvas.WriteRight(
            10,
            2,
            "Enter sends  F11 wipes",
            CellStyle.Muted);
    }

    private static void RenderActions(TerminalCanvas canvas)
    {
        canvas.DrawBox(0, 12, canvas.Width - 1, 15, " KEYER ");
        (string Key, string Label)[] primaryHints =
        [
            ("F1", "CQ"),
            ("F2", "EXCH"),
            ("F3", "TU"),
            ("F4", "MY CALL"),
            ("F5", "HIS CALL"),
            ("F6", "B4"),
            ("F7", "?"),
            ("F8", "NIL"),
            ("F12", "NR?"),
        ];
        (string Key, string Label)[] secondaryHints =
        [
            ("F9", "START"),
            ("Shift+F9", "SINGLE"),
            ("Ctrl+F9", "HST"),
            ("F10", "STOP"),
            ("Enter", "SEND"),
            ("F11", "WIPE"),
        ];
        KeyHintLayout? sharedLayout = CreateKeyHintLayout(
            canvas.Width,
            primaryHints,
            secondaryHints);
        WriteKeyHints(canvas, 13, primaryHints, sharedLayout);
        WriteKeyHints(canvas, 14, secondaryHints, sharedLayout);
    }

    private static void WriteKeyHints(
        TerminalCanvas canvas,
        int row,
        (string Key, string Label)[] hints,
        KeyHintLayout? layout = null)
    {
        int column = 2;
        for (int index = 0; index < hints.Length; index++)
        {
            (string key, string label) = hints[index];
            if (layout is not null)
            {
                column = layout.Columns[index];
            }

            if (column >= canvas.Width - 3)
            {
                break;
            }

            canvas.Write(row, column, $" {key} ", CellStyle.Key);
            int keyLength = layout?.KeyLengths[index] ?? key.Length;
            int labelColumn = column + keyLength + 3;
            canvas.Write(row, labelColumn, label, CellStyle.Muted);
            column = labelColumn + label.Length + 2;
        }
    }

    private static KeyHintLayout? CreateKeyHintLayout(
        int canvasWidth,
        (string Key, string Label)[] primaryHints,
        (string Key, string Label)[] secondaryHints)
    {
        int count = Math.Max(primaryHints.Length, secondaryHints.Length);
        var columns = new int[count];
        var keyLengths = new int[count];
        int column = 2;
        for (int index = 0; index < count; index++)
        {
            columns[index] = column;
            int primaryKeyLength = index < primaryHints.Length
                ? primaryHints[index].Key.Length
                : 0;
            int secondaryKeyLength = index < secondaryHints.Length
                ? secondaryHints[index].Key.Length
                : 0;
            int primaryLabelLength = index < primaryHints.Length
                ? primaryHints[index].Label.Length
                : 0;
            int secondaryLabelLength = index < secondaryHints.Length
                ? secondaryHints[index].Label.Length
                : 0;
            keyLengths[index] = Math.Max(primaryKeyLength, secondaryKeyLength);
            column += keyLengths[index]
                + Math.Max(primaryLabelLength, secondaryLabelLength)
                + 5;
        }

        return column <= canvasWidth - 1
            ? new KeyHintLayout(columns, keyLengths)
            : null;
    }

    private sealed record KeyHintLayout(int[] Columns, int[] KeyLengths);

    private static void RenderLog(
        TuiState state,
        TerminalCanvas canvas,
        int top,
        int bottom)
    {
        if (bottom <= top)
        {
            return;
        }

        canvas.DrawBox(0, top, canvas.Width - 1, bottom, " QSO LOG ");
        int headerRow = top + 1;
        canvas.Write(headerRow, 2, "TIME", CellStyle.Border);
        canvas.Write(headerRow, 13, "CALL", CellStyle.Border);
        if (state.UsesRstEntry)
        {
            canvas.Write(headerRow, 28, "RST", CellStyle.Border);
            canvas.Write(
                headerRow,
                35,
                state.EntryPresentation.Fields[1].Label.ToUpperInvariant(),
                CellStyle.Border);
        }
        else
        {
            canvas.Write(
                headerRow,
                28,
                EntryFieldLabel(state, 2),
                CellStyle.Border);
            canvas.Write(
                headerRow,
                39,
                EntryFieldLabel(state, 3),
                CellStyle.Border);
        }

        canvas.WriteRight(headerRow, 2, "CORRECTIONS", CellStyle.Border);

        int availableRows = Math.Max(0, bottom - top - 2);
        IReadOnlyList<Qso> qsos = state.Qsos;
        int start = Math.Max(0, qsos.Count - availableRows);
        int row = top + 2;
        for (int index = start; index < qsos.Count && row < bottom; index++)
        {
            Qso qso = qsos[index];
            canvas.Write(
                row,
                2,
                qso.Timestamp.ToString("HH:mm:ss", CultureInfo.InvariantCulture),
                CellStyle.Muted);
            canvas.Write(
                row,
                13,
                Fit(qso.Call, 13),
                qso.ExchangeError == LogError.Call
                    ? CellStyle.Error
                    : index == state.SelectedQsoIndex
                        ? CellStyle.Active
                        : CellStyle.Call);
            if (state.UsesRstEntry)
            {
                canvas.Write(
                    row,
                    28,
                    qso.Rst.ToString(CultureInfo.InvariantCulture),
                    qso.Exchange1Error == LogError.Rst
                        ? CellStyle.Error
                        : CellStyle.Value);
                canvas.Write(
                    row,
                    35,
                    Fit(JoinExchange(qso), Math.Max(1, canvas.Width - 51)),
                    HasExchangeError(qso) ? CellStyle.Error : CellStyle.Value);
            }
            else
            {
                canvas.Write(
                    row,
                    28,
                    Fit(qso.Exchange1, 9),
                    HasExchange1Error(qso) ? CellStyle.Error : CellStyle.Value);
                canvas.Write(
                    row,
                    39,
                    Fit(qso.Exchange2, 9),
                    HasExchange2Error(qso) ? CellStyle.Error : CellStyle.Value);
            }

            canvas.WriteRight(
                row,
                2,
                QsoCorrections(qso),
                QsoCorrections(qso).Length > 0
                    ? CellStyle.Error
                    : CellStyle.Value);
            row++;
        }
    }

    private static void RenderStatus(
        TuiState state,
        SessionSnapshot? snapshot,
        TerminalCanvas canvas,
        int top)
    {
        canvas.DrawBox(0, top, canvas.Width - 1, canvas.Height - 1, " STATUS ");

        string caller = CallerState(snapshot?.ActiveOperatorState);
        int pileup = snapshot?.ActiveStations?.Count ?? 0;
        string audio = AudioState(snapshot);
        CellStyle audioStyle = snapshot switch
        {
            { AudioOutputHealthy: false } => CellStyle.Error,
            { AudioDroppedBlockCount: > 0 } => CellStyle.Warning,
            { AudioUnderrunCount: > 0 } => CellStyle.Warning,
            _ => CellStyle.Good,
        };
        string telemetry =
            canvas.Width >= 120
                ? $"CALLER {caller}  |  PILEUP {pileup}  |  {audio}"
                    + $"  |  RIT {snapshot?.RitOffsetHz ?? 0} Hz"
                    + $"  BW {snapshot?.CurrentBandwidthHz ?? 500} Hz"
                    + $"  WPM {snapshot?.CurrentWordsPerMinute ?? 30}"
                : canvas.Width >= 95
                    ? $"CALLER {caller}  |  PILEUP {pileup}  |  {audio}"
                    : $"PILEUP {pileup}  |  {audio}";
        int statusWidth = Math.Max(
            1,
            canvas.Width - telemetry.Length - 6);
        canvas.Write(
            top + 1,
            2,
            Fit(state.Status, statusWidth),
            StatusStyle(state.Status));
        canvas.WriteRight(top + 1, 2, telemetry, audioStyle);

        string radioHints = canvas.Width >= 125
            ? "Tab fields  Up/Down RIT  Ctrl+Up/Down BW  PgUp/PgDn WPM"
            : canvas.Width >= 90
                ? "Tab fields  Up/Down RIT  PgUp/PgDn WPM"
                : "Tab fields  Up/Down RIT";
        string viewHints = canvas.Width >= 125
            ? "? help outside CALL  Ctrl/Alt+S settings  Ctrl+T results  Ctrl+G diagnostics"
            : canvas.Width >= 90
                ? "? help outside CALL  Ctrl/Alt+S settings  Ctrl+T/G views"
                : "? help outside CALL  Ctrl+Q quit";
        canvas.Write(top + 2, 2, radioHints, CellStyle.Muted);
        canvas.WriteRight(top + 2, 2, viewHints, CellStyle.Muted);
    }

    private static CellStyle StatusStyle(string status)
    {
        if (status.Contains("rejected", StringComparison.OrdinalIgnoreCase)
            || status.Contains("error", StringComparison.OrdinalIgnoreCase)
            || status.Contains("failed", StringComparison.OrdinalIgnoreCase))
        {
            return CellStyle.Error;
        }

        if (status.Contains("logged", StringComparison.OrdinalIgnoreCase)
            || status.Contains("running", StringComparison.OrdinalIgnoreCase))
        {
            return CellStyle.Good;
        }

        return CellStyle.Value;
    }

    private static string AudioState(SessionSnapshot? snapshot) =>
        snapshot switch
        {
            null => "AUDIO READY",
            { AudioOutputHealthy: false } => "AUDIO FAULT",
            { AudioDroppedBlockCount: > 0 } =>
                $"AUDIO DROP {snapshot.AudioDroppedBlockCount}",
            { AudioUnderrunCount: > 0 } =>
                $"AUDIO UNDERRUN {snapshot.AudioUnderrunCount}",
            _ => "AUDIO OK",
        };

    private static string StateSeed(TuiState state, SessionSnapshot? snapshot) =>
        snapshot?.Seed.ToString(CultureInfo.InvariantCulture)
        ?? (state.Seed == 0
            ? "not started"
            : state.Seed.ToString(CultureInfo.InvariantCulture));

    private static void RenderCompact(TuiState state, TerminalCanvas canvas)
    {
        SessionSnapshot? snapshot = state.Snapshot;
        canvas.DrawBox(0, 0, canvas.Width - 1, Math.Min(2, canvas.Height - 1), "");
        canvas.Write(1, 2, "MORSE RUNNER XPLAT", CellStyle.Title);
        canvas.WriteRight(
            1,
            2,
            snapshot?.State.ToString().ToUpperInvariant() ?? "READY",
            CellStyle.Accent);

        if (canvas.Height < 8)
        {
            return;
        }

        canvas.Write(3, 1, "CALL", CellStyle.Border);
        canvas.Write(4, 1, Fit(state.Call, canvas.Width - 2), CellStyle.Active);
        canvas.Write(5, 1, CompactEntrySummary(state), CellStyle.Value);
        canvas.Write(
            7,
            1,
            $"F9 START  F10 STOP  ENTER LOG  F11 WIPE",
            CellStyle.Muted);
        if (canvas.Height > 10)
        {
            canvas.Write(
                9,
                1,
                $"SCORE {snapshot?.Score ?? 0}  PILEUP "
                + $"{snapshot?.ActiveStations?.Count ?? 0}  RATE "
                + $"{snapshot?.QsoRatePerHour ?? 0}",
                CellStyle.Accent);
        }

        canvas.Write(
            canvas.Height - 2,
            1,
            state.Status,
            StatusStyle(state.Status));
        canvas.Write(
            canvas.Height - 1,
            1,
            "Terminal is compact. Resize to at least 70 x 22.",
            CellStyle.Warning);
    }

    private static void RenderHelp(TerminalCanvas canvas)
    {
        canvas.DrawBox(
            0,
            0,
            canvas.Width - 1,
            canvas.Height - 1,
            " MORSE RUNNER XPLAT  |  KEYBOARD REFERENCE ");
        string[] lines =
        [
            "F1 CQ        F2 Exchange     F3 TU          F4 My call",
            "F5 His call  F6 QSO B4       F7 ?           F8 NIL",
            "F9 Pile-Up   Shift+F9 Single Ctrl+F9 HST    F10 Stop",
            "F11 Wipe     F12 NR?          Enter Send",
            "",
            "Insert or semicolon sends his call and exchange.",
            "In the callsign field, ? enters a CE wildcard; elsewhere it opens Help.",
            "Period, comma, plus, or left bracket sends TU and logs.",
            "Tab and Shift+Tab move through entry fields.",
            "Up/Down changes RIT. Ctrl+Up/Down changes bandwidth.",
            "Page Up/Page Down changes speed. Escape aborts.",
            "Ctrl+Left/Right changes contest before a session.",
            "Alt+Left/Right changes run mode. Ctrl+D changes duration.",
            "Alt+Up/Down selects a logged QSO; callsign information is optional.",
            "Ctrl+1..6 toggles QSK, QSB, QRM, QRN, Flutter, and LIDs.",
            "Ctrl+S or Alt+S settings, Ctrl+T results, Ctrl+G diagnostics.",
            "Ctrl+A toggles WAV recording for the next local session.",
            "Ctrl+E exports JSON. Ctrl+Shift+E exports Cabrillo.",
            "Ctrl+O opens the latest completed WAV recording.",
            "Ctrl+P pauses, Ctrl+R resumes, Ctrl+U keeps activity continuous.",
            "Ctrl+W or Alt+W wipes, Ctrl+Q quits.",
            "",
            "Press ? to return.",
        ];

        int row = 2;
        foreach (string line in lines)
        {
            if (row >= canvas.Height - 1)
            {
                break;
            }

            canvas.Write(
                row,
                3,
                line,
                line.Length == 0 ? CellStyle.Default : CellStyle.Value);
            row++;
        }
    }

    private static string CallerState(OperatorState? state) =>
        state switch
        {
            null => "IDLE",
            OperatorState.NeedPreviousEnd => "WAITING",
            OperatorState.NeedQso => "CALLING",
            OperatorState.NeedNumber => "NEED EXCHANGE",
            OperatorState.NeedCall => "CORRECT CALL",
            OperatorState.NeedCallAndNumber => "CORRECT CALL+EXCHANGE",
            OperatorState.NeedEnd => "NEED TU",
            OperatorState.Done => "COMPLETE",
            OperatorState.Failed => "GONE",
            _ => throw new ArgumentOutOfRangeException(nameof(state), state, null),
        };

    private static string RunModeName(RunModeId runMode) =>
        runMode.Value switch
        {
            "rmPileup" => "Pile-Up",
            "rmSingle" => "Single Calls",
            "rmWpx" => "WPX Competition",
            "rmHst" => "HST Competition",
            _ => runMode.Value,
        };

    private static string DurationName(int minutes) =>
        minutes == 0 ? "unlimited" : $"{minutes} min";

    private static string SerialRangeName(SerialNumberRangeMode mode) =>
        mode switch
        {
            SerialNumberRangeMode.StartOfContest => "start of contest",
            SerialNumberRangeMode.MidContest => "mid contest",
            SerialNumberRangeMode.EndOfContest => "end of contest",
            SerialNumberRangeMode.Custom => "custom",
            _ => mode.ToString(),
        };

    private static string OnOff(bool enabled) =>
        enabled ? "ON" : "off";

    private static string JoinExchange(Qso qso)
    {
        if (String.IsNullOrWhiteSpace(qso.Exchange1))
        {
            return qso.Exchange2;
        }

        return String.IsNullOrWhiteSpace(qso.Exchange2)
            ? qso.Exchange1
            : qso.Exchange1 + " " + qso.Exchange2;
    }

    private static string QsoCorrections(Qso qso) =>
        qso.AwaitingStationConfirmation ? string.Empty : qso.ErrorText;

    private static bool HasExchangeError(Qso qso) =>
        !qso.AwaitingStationConfirmation
        && (qso.Exchange1Error is not LogError.None and not LogError.Rst
            || qso.Exchange1SecondaryError != LogError.None
            || qso.Exchange2Error != LogError.None
            || qso.Exchange2SecondaryError != LogError.None);

    private static bool HasExchange1Error(Qso qso) =>
        !qso.AwaitingStationConfirmation
        && (qso.Exchange1Error != LogError.None
            || qso.Exchange1SecondaryError != LogError.None);

    private static bool HasExchange2Error(Qso qso) =>
        !qso.AwaitingStationConfirmation
        && (qso.Exchange2Error != LogError.None
            || qso.Exchange2SecondaryError != LogError.None);

    private static string CompactEntrySummary(TuiState state) => String.Join(
        "  ",
        state.EntryPresentation.Fields.Select(
            field => $"{field.Label.ToUpperInvariant()} {state.Fields[(int)field.Target]}"));

    private static string EntryFieldLabel(TuiState state, int field) =>
        field switch
        {
            0 => "CALL",
            1 or 2 or 3 => state.EntryPresentation.Fields.SingleOrDefault(
                entry => (int)entry.Target == field)?.Label.ToUpperInvariant() ?? String.Empty,
            _ => throw new ArgumentOutOfRangeException(nameof(field), field, null),
        };

    private static string Fit(string value, int width)
    {
        width = Math.Max(0, width);
        if (value.Length > width)
        {
            return width > 1 ? value[..(width - 1)] + "…" : value[..width];
        }

        return value.PadRight(width);
    }

    private enum CellStyle
    {
        Default,
        Border,
        Title,
        Accent,
        Active,
        Muted,
        Good,
        Warning,
        Error,
        Value,
        Call,
        Key,
    }

    private sealed class TerminalCanvas
    {
        private readonly char[] _characters;
        private readonly CellStyle[] _styles;

        public TerminalCanvas(int width, int height)
        {
            Width = width;
            Height = height;
            _characters = new char[checked(width * height)];
            Array.Fill(_characters, ' ');
            _styles = new CellStyle[_characters.Length];
        }

        public int Width { get; }

        public int Height { get; }

        public void DrawBox(
            int left,
            int top,
            int right,
            int bottom,
            string title)
        {
            left = Math.Clamp(left, 0, Width - 1);
            right = Math.Clamp(right, left, Width - 1);
            top = Math.Clamp(top, 0, Height - 1);
            bottom = Math.Clamp(bottom, top, Height - 1);
            for (int column = left + 1; column < right; column++)
            {
                Set(top, column, '─', CellStyle.Border);
                Set(bottom, column, '─', CellStyle.Border);
            }

            for (int row = top + 1; row < bottom; row++)
            {
                Set(row, left, '│', CellStyle.Border);
                Set(row, right, '│', CellStyle.Border);
            }

            Set(top, left, '┌', CellStyle.Border);
            Set(top, right, '┐', CellStyle.Border);
            Set(bottom, left, '└', CellStyle.Border);
            Set(bottom, right, '┘', CellStyle.Border);
            if (!String.IsNullOrEmpty(title))
            {
                Write(top, left + 2, title, CellStyle.Title);
            }
        }

        public void Write(
            int row,
            int column,
            string value,
            CellStyle style)
        {
            if (row < 0 || row >= Height || String.IsNullOrEmpty(value))
            {
                return;
            }

            int sourceIndex = 0;
            if (column < 0)
            {
                sourceIndex = -column;
                column = 0;
            }

            while (sourceIndex < value.Length && column < Width)
            {
                Set(row, column, value[sourceIndex], style);
                sourceIndex++;
                column++;
            }
        }

        public void WriteRight(
            int row,
            int rightPadding,
            string value,
            CellStyle style)
        {
            int column = Math.Max(0, Width - rightPadding - value.Length);
            Write(row, column, value, style);
        }

        public string Render(bool useColor)
        {
            var output = new StringBuilder(
                checked(Width * Height + Height * Environment.NewLine.Length));
            for (int row = 0; row < Height; row++)
            {
                CellStyle currentStyle = CellStyle.Default;
                for (int column = 0; column < Width; column++)
                {
                    int index = checked((row * Width) + column);
                    CellStyle style = _styles[index];
                    if (useColor && style != currentStyle)
                    {
                        output.Append(Ansi(style));
                        currentStyle = style;
                    }

                    output.Append(_characters[index]);
                }

                if (useColor && currentStyle != CellStyle.Default)
                {
                    output.Append("\u001b[0m");
                }

                if (row < Height - 1)
                {
                    output.Append(Environment.NewLine);
                }
            }

            return output.ToString();
        }

        private void Set(
            int row,
            int column,
            char character,
            CellStyle style)
        {
            if (row < 0 || row >= Height || column < 0 || column >= Width)
            {
                return;
            }

            int index = checked((row * Width) + column);
            _characters[index] = character;
            _styles[index] = style;
        }

        private static string Ansi(CellStyle style) =>
            style switch
            {
                CellStyle.Default => "\u001b[0m",
                CellStyle.Border => "\u001b[0;36m",
                CellStyle.Title => "\u001b[1;36m",
                CellStyle.Accent => "\u001b[1;33m",
                // Bright text is essential here: terminals commonly render
                // black ANSI text on a blue/cyan background as low-contrast
                // gray, especially in Windows Terminal themes.
                CellStyle.Active => "\u001b[1;97;44m",
                CellStyle.Muted => "\u001b[0;90m",
                CellStyle.Good => "\u001b[1;32m",
                CellStyle.Warning => "\u001b[1;33m",
                CellStyle.Error => "\u001b[1;31m",
                CellStyle.Value => "\u001b[1;37m",
                CellStyle.Call => "\u001b[1;33m",
                CellStyle.Key => "\u001b[1;97;44m",
                _ => "\u001b[0m",
            };
    }
}
