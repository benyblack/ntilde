using System;
using System.Collections.Generic;
using System.Linq;
using System.ComponentModel;
using System.Text;
using ModelContextProtocol.Server;
using Ntilde.VtContract;

namespace Ntilde.McpServer.Tools;

[McpServerToolType]
public sealed class VtTools
{
    // Docs that describe VT coverage / known gaps, in preference order.
    private static readonly string[] ConformanceDocs =
    {
        "vt_coverage_matrix.md",
        "vt_ghostty_gap_matrix.md",
        "TechnicalGapChecklist.md",
    };

    [McpServerTool(Name = "ntilde.get_vt_conformance_summary"),
     Description("Returns Ntilde's VT/ANSI conformance status and known terminal gaps, gathered from the repo's coverage/gap matrices (e.g. docs/vt_coverage_matrix.md). Use before changing parser/rendering behavior to understand what is and isn't supported.")]
    public static string GetVtConformanceSummary(RepoContext repo)
    {
        var sb = new StringBuilder();
        foreach (var doc in ConformanceDocs)
        {
            if (repo.TryReadDoc(doc, out var content, out _))
            {
                sb.Append("## Source: docs/").Append(doc).Append("\n\n");
                sb.Append(content.TrimEnd()).Append("\n\n");
            }
        }

        if (sb.Length == 0)
        {
            return "VT conformance documents could not be located. " +
                   "Expected one of: docs/" + string.Join(", docs/", ConformanceDocs) +
                   " (set NTILDE_REPO_ROOT if running outside the repo).";
        }

        return sb.ToString().TrimEnd();
    }

    // Curated explanations for the most common control sequences, keyed by a normalized token.
    // CSI entries are keyed by final byte ("CSI:J"); OSC by numeric code ("OSC:0"); a few ESC/DCS.
    private static readonly Dictionary<string, string> ContractSequenceTable =
        VtCapabilityCatalog.All.ToDictionary(
            capability => capability.Key,
            FormatCapabilityDescription,
            StringComparer.Ordinal);

    private static readonly Dictionary<string, string> SequenceTable = new()
    {
        ["CSI:A"] = "CUU — Cursor Up Ps times.",
        ["CSI:B"] = "CUD — Cursor Down Ps times.",
        ["CSI:C"] = "CUF — Cursor Forward Ps times.",
        ["CSI:D"] = "CUB — Cursor Back Ps times.",
        ["CSI:H"] = "CUP — Cursor Position to row;col (1-based).",
        ["CSI:J"] = "ED — Erase in Display (0=below, 1=above, 2=all, 3=all+scrollback).",
        ["CSI:K"] = "EL — Erase in Line (0=right, 1=left, 2=whole line).",
        ["CSI:L"] = "IL — Insert Ps blank lines.",
        ["CSI:M"] = "DL — Delete Ps lines.",
        ["CSI:P"] = "DCH — Delete Ps characters (count clamped to the line width).",
        ["CSI:S"] = "SU — Scroll Up Ps lines (count clamped, see #124).",
        ["CSI:T"] = "SD — Scroll Down Ps lines.",
        ["CSI:X"] = "ECH — Erase Ps characters.",
        ["CSI:@"] = "ICH — Insert Ps blank characters.",
        ["CSI:b"] = "REP — Repeat the preceding character Ps times. NOT currently handled by Ntilde's parser (it has no REP handler; CSI params are clamped generically but the sequence is a no-op).",
        ["CSI:d"] = "VPA — Line Position Absolute (row Ps).",
        ["CSI:m"] = "SGR — Select Graphic Rendition (colors/bold/underline/etc.).",
        ["CSI:r"] = "DECSTBM — Set Top/Bottom margins (scroll region).",
        ["CSI:h"] = "SM / DECSET — Set (mode/private mode), e.g. ?1049h = alt screen, ?25h = show cursor, ?2004h = bracketed paste.",
        ["CSI:l"] = "RM / DECRST — Reset (mode/private mode), e.g. ?1049l = leave alt screen, ?25l = hide cursor.",
        ["CSI:n"] = "DSR — Device Status Report (e.g. 6n = cursor position report).",
        ["CSI:c"] = "DA — Device Attributes (primary/secondary).",
        ["CSI:q"] = "DECSCUSR (with space intermediate) — set cursor style.",
        ["OSC:0"] = "Set icon name and window title.",
        ["OSC:2"] = "Set window title.",
        ["OSC:7"] = "Report current working directory (file:// URI).",
        ["OSC:8"] = "Hyperlink (OSC 8 ; params ; URI ST … ST).",
        ["OSC:52"] = "Clipboard get/set (base64). NOT currently supported by Ntilde — HandleOsc ignores OSC 52 (see docs/vt_coverage_matrix.md).",
        ["OSC:133"] = "Shell integration markers (A=prompt, B=cmd start, C=cmd accepted, D=cmd finished).",
        ["OSC:1337"] = "iTerm2 proprietary (incl. inline images: 1337;File=…).",
        ["OSC:1339"] = "Tunneled Sixel/Kitty image payload.",
        ["ESC:c"] = "RIS — Reset to Initial State (full terminal reset).",
        ["ESC:7"] = "DECSC — Save cursor.",
        ["ESC:8"] = "DECRC — Restore cursor.",
        ["ESC:M"] = "RI — Reverse Index (scroll down if at top).",
        ["DCS"] = "Device Control String — used by Ntilde for Sixel images (… q … ST).",
        ["APC"] = "Application Program Command — used by Ntilde for Kitty graphics (ESC _ G … ST).",
    };

    /// <summary>
    /// Final bytes whose bare form is bounded by parameter COUNT as well, because a longer
    /// parameter list selects a different function. <c>MaxBareParameters</c> is the largest count
    /// that is still the bare sequence; <c>ExactForms</c> names the counts that are a different
    /// DEFINED sequence. A count that is neither is simply not a form anyone defined, and saying
    /// which sequence it is would be a guess. Mirrors the argCount identity guards in
    /// <c>AnsiParser.HandleCsi</c>.
    /// </summary>
    private static readonly Dictionary<char, (int MaxBareParameters, Dictionary<int, string> ExactForms)> ParameterDiscriminatedFinals = new()
    {
        // CSI Ps T is SD, one parameter. CSI Ps;Ps;Ps;Ps;Ps T is xterm's
        // initiate-highlight-mouse-tracking, exactly five. Two to four is neither.
        ['T'] = (1, new Dictionary<int, string>
        {
            [5] = "xterm initiate-highlight-mouse-tracking",
        }),
    };

    /// <summary>
    /// Final bytes that keep a defined meaning when a leader or an intermediate byte is present,
    /// mapped to the qualifiers they accept. Mirrors the per-case guards in
    /// <c>AnsiParser.HandleCsi</c> - see the <c>bare</c> local there. A final byte absent from
    /// this table is only itself in its bare form.
    /// </summary>
    private static readonly Dictionary<char, string> QualifiedFinalBytes = new()
    {
        ['h'] = "?",    // DECSET
        ['l'] = "?",    // DECRST
        ['n'] = "?",    // DECXCPR
        ['J'] = "?",    // DECSED
        ['K'] = "?",    // DECSEL
        ['c'] = ">",    // DA2 - secondary device attributes
        ['u'] = "?><=", // kitty keyboard protocol
        ['q'] = " ",    // DECSCUSR (space intermediate)
        ['p'] = "$?",   // DECRQM
    };

    [McpServerTool(Name = "ntilde.explain_escape_sequence"),
     Description("Explains a VT/ANSI escape sequence (standard meaning). Accepts forms like 'ESC[2J', '\\x1b[2J', 'CSI 2 J', 'CSI ?25h', 'OSC 7', or 'ESC c'. Entries note where Ntilde does NOT handle a sequence; for the authoritative support matrix use ntilde.get_vt_conformance_summary.")]
    public static string ExplainEscapeSequence(
        [Description("The escape sequence to explain, e.g. 'ESC[2J', 'CSI ?1049h', 'OSC 8', 'ESC c'.")] string sequence)
    {
        if (string.IsNullOrWhiteSpace(sequence))
        {
            return "Provide a sequence, e.g. 'ESC[2J', 'CSI ?25h', 'OSC 7', or 'ESC c'.";
        }

        // Classify DCS representations from untouched input before alias normalization.
        string original = sequence.TrimStart();
        // Real ESC bytes or an escape notation mean exact bytes, not a readable spelling with formatting spaces.
        bool rawBytes = original.Contains('\u001b') || original.Contains('\u009d') || original.Contains("\\x1b", System.StringComparison.OrdinalIgnoreCase)
            || original.Contains("\\e", System.StringComparison.OrdinalIgnoreCase);
        DcsInputRepresentation dcsRepresentation = ClassifyDcsInput(original);

        // Normalize common notations to a canonical introducer + body.
        string s = sequence.Trim()
            .Replace("", "ESC", System.StringComparison.Ordinal)
            .Replace("\\x1b", "ESC", System.StringComparison.OrdinalIgnoreCase)
            .Replace("\\e", "ESC", System.StringComparison.OrdinalIgnoreCase);

        string upper = s.ToUpperInvariant();

        // CSI: "ESC[", "ESC [" or "CSI"
        string? csiBody = null;
        if (upper.StartsWith("ESC[", System.StringComparison.Ordinal)) csiBody = s.Substring(4);
        else if (upper.StartsWith("ESC [", System.StringComparison.Ordinal)) csiBody = s.Substring(5);
        else if (upper.StartsWith("CSI", System.StringComparison.Ordinal)) csiBody = s.Substring(3);
        if (csiBody is not null)
        {
            // In exact bytes, one space directly before SL's '@' or SR's 'A' is the SP intermediate, which the stripping below would lose.
            if (rawBytes && csiBody.Length >= 2 && csiBody[^2] == ' ' && (csiBody[^1] is '@' or 'A') && (csiBody.Length == 2 || csiBody[^3] != ' '))
            {
                csiBody = csiBody[..^2] + "SP" + csiBody[^1];
            }

            // Strip whitespace the user added for readability ("CSI 2 J") so it isn't mistaken for
            // an intermediate byte. Real intermediates are punctuation (0x21–0x2F) and survive.
            string body = new string(csiBody.Where(c => !char.IsWhiteSpace(c)).ToArray());
            if (body.Length == 0) return "Incomplete CSI sequence (no final byte).";
            char finalByte = body[^1];
            string prefix = body[..^1]; // leader/params + any intermediate bytes

            // The curated table is keyed by final byte only, but intermediate bytes can select a
            // different function (e.g. DECSCUSR is `CSI Ps SP q`), so surface them explicitly.
            string intermediates = new string(prefix.Where(c => c >= '\x21' && c <= '\x2F').ToArray());
            string note = intermediates.Length > 0
                ? $" [intermediate byte(s) '{intermediates}' present — may select a different function than the bare final byte]"
                : string.Empty;

            string key = "CSI:" + finalByte;
            // A leader or an intermediate byte selects a DIFFERENT function, so neither table's
            // description of the bare final byte may be used for a qualified spelling unless that
            // spelling is itself defined. CSI > 2 T is XTRMTITLE, which the parser ignores (#274),
            // so calling it SD tells the reader the opposite of what Ntilde does. (CSI ? 1;1;0 S,
            // XTSMGRAPHICS, is answered and explained separately above.)
            //
            // CHA used to be special-cased here as a "qualified form ... currently processed as
            // CHA", mirroring the parser's missing leader guard. That guard now exists, and the
            // special case is replaced by the general rule below.
            string qualifiers = new string(prefix.Where(c => !((c >= '0' && c <= '9') || c is ';' or ':')).ToArray());
            bool hasStandardParameterList = qualifiers.Length == 0;
            bool isDefinedQualifiedForm = !hasStandardParameterList
                && QualifiedFinalBytes.TryGetValue(finalByte, out string? accepted)
                && qualifiers.All(accepted.Contains);

            // A private-parameter byte is a leader only in the FIRST position, and no parameter
            // byte may follow an intermediate. AnsiParser.HandleCsi discards both shapes outright
            // (the VT500 state machine sends them to csi_ignore), so they are malformed rather
            // than "some other function", and saying the latter would be a different wrong answer.
            bool privateByteOutOfPlace = false;
            for (int i = 1; i < prefix.Length; i++)
            {
                if (prefix[i] >= '\x3C' && prefix[i] <= '\x3F') { privateByteOutOfPlace = true; break; }
            }

            int firstIntermediateIndex = -1;
            for (int i = 0; i < prefix.Length; i++)
            {
                if (prefix[i] >= '\x21' && prefix[i] <= '\x2F') { firstIntermediateIndex = i; break; }
            }

            bool parameterAfterIntermediate = false;
            for (int i = firstIntermediateIndex + 1; firstIntermediateIndex >= 0 && i < prefix.Length; i++)
            {
                if (prefix[i] >= '\x30' && prefix[i] <= '\x3F') { parameterAfterIntermediate = true; break; }
            }

            if (privateByteOutOfPlace || parameterAfterIntermediate)
            {
                return $"CSI sequence with final byte '{finalByte}': malformed. "
                     + (privateByteOutOfPlace
                         ? "A private-parameter byte ('<', '=', '>', '?') is only meaningful as the leader, in the first position. "
                         : "No parameter byte may follow an intermediate byte. ")
                     + "Ntilde's parser discards the whole sequence.";
            }

            if (finalByte is 'h' or 'l' && prefix is "?3" or "?40"
                && ContractSequenceTable.TryGetValue("DEC:" + prefix[1..], out string? columnMode))
            {
                return columnMode;
            }

            if (finalByte == 'c' && qualifiers == "=")
            {
                return ExplainTertiaryDeviceAttributes(prefix);
            }

            // DECSED shares 'J' with ED; the catalogue's own entry says what it does (it spares protected characters).
            if (finalByte == 'J' && qualifiers == "?" && ContractSequenceTable.TryGetValue("CSI:?J", out string? decsed))
            {
                return $"CSI sequence, final byte 'J'{note}: {decsed}";
            }

            if (finalByte == 'z' && qualifiers == "$")
            {
                return ExplainRectangularErase(prefix[..^1]) + note;
            }

            if (finalByte is 'r' or 't' && qualifiers == "$")
            {
                return ExplainRectangularAttributes(finalByte, prefix[..^1]) + note;
            }

            if (finalByte == 'x' && qualifiers == "*")
            {
                return ExplainAttributeChangeExtent(prefix[..^1]) + note;
            }

            if (finalByte == 'y' && qualifiers == "*")
            {
                return ExplainRectangleChecksum(prefix[..^1]) + note;
            }

            if (finalByte is '{' or '}' && qualifiers == "#" && prefix.EndsWith('#'))
            {
                return ExplainXtermSgrStack(finalByte, prefix[..^1]) + note;
            }

            if (finalByte is 's' or 'r' && qualifiers == "?")
            {
                return ExplainXtermModeSave(finalByte, prefix[1..]) + note;
            }

            if (finalByte is 'P' or 'Q' or 'R' && qualifiers == "#" && prefix.EndsWith('#'))
            {
                return ExplainXtermColorStack(finalByte, prefix[..^1]) + note;
            }

            if (finalByte is 'x' or 'v' && qualifiers == "$")
            {
                return ExplainRectangleCopyFill(finalByte, prefix[..^1]) + note;
            }

            if (finalByte is '}' or '~' && qualifiers == "'" && prefix.EndsWith('\''))
            {
                return ExplainColumnEdit("CSI:'" + finalByte, finalByte, prefix[..^1]) + note;
            }

            // SL and SR are CSI Pn SP @ / CSI Pn SP A. Whitespace is stripped above, so a literal space cannot be told apart
            // from formatting; the ctlseqs spelling "SP" names the intermediate explicitly.
            if (finalByte is '@' or 'A' && qualifiers == "SP" && prefix.EndsWith("SP", StringComparison.Ordinal))
            {
                return ExplainColumnEdit("CSI:SP" + finalByte, finalByte, prefix[..^2]);
            }

            // XTSMGRAPHICS shares 'S' with SU but never scrolls (#274); it is answered (#872).
            if (finalByte == 'S' && qualifiers == "?")
            {
                return "CSI sequence, final byte 'S': " + ContractSequenceTable["CSI:?S"];
            }

            // xterm key-modifier options share 'm' with SGR but are never SGR (#829).
            if (finalByte == 'm' && qualifiers is ">" or "?")
            {
                return ExplainXtermModifyKeys(qualifiers[0], prefix[1..]);
            }

            // Parameter count can select a different function too, and the leader/intermediate
            // gate below cannot see it: CSI 1;2;3;4;5 T has no qualifier bytes at all, so it
            // reads as a plain parameter list and used to be described as SD - a sequence the
            // parser deliberately ignores.
            if (hasStandardParameterList
                && prefix.Length > 0
                && ParameterDiscriminatedFinals.TryGetValue(finalByte, out var discriminated))
            {
                // Two different counts are needed, and conflating them is what the previous two
                // revisions of this got wrong in turn.
                //
                // "Is it still the bare sequence?" is the parser's question, and AnsiParser's
                // parameter loop treats ';' and ':' alike (see the estimatedArgs scan and the ':'
                // case), so CSI 1:2 T is two parameters there and its argCount guard ignores it.
                // That calls for the flattened count.
                //
                // "Then which sequence IS it?" is a different question, and only top-level
                // parameters answer it: ':' introduces subparameters, and the xterm form below
                // wants five semicolon-separated fields, not one field with five subparameters.
                // So a colon anywhere disqualifies the named form even when the flattened count
                // matches.
                int flattenedCount = prefix.Split(';', ':').Length;
                int topLevelCount = prefix.Split(';').Length;
                bool hasSubParameters = prefix.Contains(':', StringComparison.Ordinal);

                if (flattenedCount > discriminated.MaxBareParameters)
                {
                    // Only an exact top-level match names another sequence. Anything else matches
                    // nothing anyone defined, and naming one would trade one wrong answer for
                    // another.
                    return !hasSubParameters && discriminated.ExactForms.TryGetValue(topLevelCount, out string? exactForm)
                        ? $"CSI sequence with final byte '{finalByte}': {exactForm} ({topLevelCount} parameters), "
                          + "not the single-parameter form. Not implemented; Ntilde's parser ignores it."
                        : $"CSI sequence with final byte '{finalByte}': this parameter list matches no "
                          + $"defined form for this final byte (the bare sequence takes at most "
                          + $"{discriminated.MaxBareParameters} parameter(s)"
                          + (hasSubParameters ? ", and ':' subparameters are not part of any form here" : string.Empty)
                          + "). Ntilde's parser ignores it.";
                }
            }

            if (!hasStandardParameterList && !isDefinedQualifiedForm)
            {
                return $"CSI sequence with final byte '{finalByte}'{note}: the leader/intermediate "
                     + $"'{qualifiers}' selects a different function than the bare final byte, and that "
                     + "form is not in the curated table. Ntilde's parser ignores it.";
            }

            return ((ContractSequenceTable.TryGetValue("CSI:" + body, out var desc))
                    || ContractSequenceTable.TryGetValue(key, out desc)
                    || SequenceTable.TryGetValue(key, out desc))
                ? $"CSI sequence, final byte '{finalByte}'{note}: {desc}"
                : $"CSI sequence with final byte '{finalByte}'{note}: not in the curated table. Params/intermediates: '{prefix}'.";
        }

        // DEC mode names are catalog identifiers rather than literal escape sequences.
        if (upper.StartsWith("DEC ", StringComparison.Ordinal))
        {
            string mode = s.Substring(4).Trim();
            if (ContractSequenceTable.TryGetValue("DEC:" + mode, out var description))
                return $"DEC mode {mode}: {description}";
        }

        // OSC: "ESC]", "ESC ]" or "OSC"
        string? oscBody = null;
        if (upper.StartsWith("ESC]", System.StringComparison.Ordinal)) oscBody = s.Substring(4);
        else if (upper.StartsWith("ESC ]", System.StringComparison.Ordinal)) oscBody = s.Substring(5);
        else if (upper.StartsWith("OSC", System.StringComparison.Ordinal)) oscBody = s.Substring(3);
        else if (s.StartsWith('\u009d')) oscBody = s.Substring(1);
        if (oscBody is not null)
        {
            string body = oscBody.Trim().TrimStart(' ');
            // Validate framing before alias normalization can mix literal and printable escapes.
            string? exactBody = GetOscCatalogPayload(original, body, rawBytes);
            string exactKey = "OSC:" + exactBody?.Replace(';', ':');
            if (!rawBytes) exactKey = exactKey.Replace(' ', ':');
            if (exactBody is not null && !exactBody.Contains(':') && ContractSequenceTable.TryGetValue(exactKey, out var exactDescription))
                return $"OSC {exactBody}: {exactDescription}";
            // Leading numeric code up to ';' or space.
            int i = 0;
            while (i < body.Length && char.IsDigit(body[i])) i++;
            string code = body[..i];
            string key = "OSC:" + code;
            return (ContractSequenceTable.TryGetValue(key, out var desc) || SequenceTable.TryGetValue(key, out desc))
                ? $"OSC {code}: {desc}"
                : $"OSC sequence (code '{code}'): not in the curated table.";
        }

        // DCS: literal "DCS" or the 7-bit introducer ESC P ("ESCP" / "ESC P"). Check before the
        // generic ESC handling so the 'P' isn't misread as a simple ESC sequence.
        int dcsPrefixLength = GetDcsPrefixLength(upper);
        if (dcsPrefixLength > 0)
            return ExplainDcs(original, dcsRepresentation);

        // APC: literal "APC" or the 7-bit introducer ESC _ ("ESC_" / "ESC _").
        if (upper.StartsWith("APC", System.StringComparison.Ordinal)
            || upper.StartsWith("ESC_", System.StringComparison.Ordinal)
            || upper.StartsWith("ESC _", System.StringComparison.Ordinal))
            return "APC: " + SequenceTable["APC"];

        // Other ESC Fe / simple ESC sequences: "ESC c", "ESC 7", "ESC M".
        if (upper.StartsWith("ESC", System.StringComparison.Ordinal))
        {
            string rest = s.Substring(3).Trim();
            if (rest.Length > 0)
            {
                string key = "ESC:" + rest[0];
                if (SequenceTable.TryGetValue(key, out var desc))
                    return $"ESC {rest[0]}: {desc}";
            }
        }

        return $"Unrecognized sequence '{sequence}'. Use forms like 'ESC[2J', 'CSI ?25h', 'OSC 7', 'ESC c', 'DCS', or 'APC'.";
    }

    private static int GetDcsPrefixLength(string sequence)
    {
        if (sequence.StartsWith("DCS", StringComparison.Ordinal)) return 3;
        if (sequence.StartsWith("ESCP", StringComparison.Ordinal)) return 4;
        if (sequence.StartsWith("ESC P", StringComparison.Ordinal)) return 5;
        return sequence.StartsWith('\u0090') ? 1 : 0;
    }

    private static string? GetOscCatalogPayload(string original, string abstractBody, bool rawBytes)
    {
        // Only the explicit abstract catalog spelling may omit framing.
        if (!rawBytes && original.StartsWith("OSC", StringComparison.OrdinalIgnoreCase)) return abstractBody;
        string? framed;
        if (OscIntroducerLength(original) > 0) framed = original;
        else if (original.StartsWith("\\x1b", StringComparison.OrdinalIgnoreCase) || original.StartsWith("\\e", StringComparison.OrdinalIgnoreCase))
        {
            if (original.Any(char.IsControl)) return null;
            framed = original.Replace("\\x1b", "\x1b", StringComparison.OrdinalIgnoreCase)
                .Replace("\\e", "\x1b", StringComparison.OrdinalIgnoreCase)
                .Replace("\\x07", "\x07", StringComparison.OrdinalIgnoreCase)
                .Replace("\\a", "\x07", StringComparison.OrdinalIgnoreCase);
        }
        else if (!rawBytes) framed = TextualOscFraming(original);
        else return null;
        if (framed is null) return null;
        int open = OscIntroducerLength(framed);
        if (open == 0) return null;
        int close = framed.EndsWith('\x07') ? 1 : TerminatorLength(framed);
        return close > 0 && framed.Length >= open + close ? framed[open..^close] : null;
    }

    private static int OscIntroducerLength(string framed)
    {
        if (framed.StartsWith("\x1b]", StringComparison.Ordinal)) return 2;
        return framed.StartsWith('\u009d') ? 1 : 0;
    }

    private static string? TextualOscFraming(string original)
    {
        int open;
        if (original.StartsWith("ESC ]", StringComparison.OrdinalIgnoreCase)) open = 5;
        else if (original.StartsWith("ESC]", StringComparison.OrdinalIgnoreCase)) open = 4;
        else return null;
        return original.EndsWith("ESC\\", StringComparison.Ordinal) ? "\x1b]" + original[open..^4] + "\x1b\\" : null;
    }

    private enum DcsInputRepresentation { Other, Raw, Escaped, Textual, Abstract }

    private static DcsInputRepresentation ClassifyDcsInput(string original)
    {
        if (original.StartsWith('\x1b') || original.StartsWith('\u0090'))
            return DcsInputRepresentation.Raw;
        if (original.StartsWith("\\x1b", StringComparison.OrdinalIgnoreCase)
            || original.StartsWith("\\e", StringComparison.OrdinalIgnoreCase))
            return DcsInputRepresentation.Escaped;
        if (original.StartsWith("ESC P", StringComparison.OrdinalIgnoreCase)
            || original.StartsWith("ESCP", StringComparison.OrdinalIgnoreCase))
            return DcsInputRepresentation.Textual;
        return original.StartsWith("DCS", StringComparison.OrdinalIgnoreCase)
            ? DcsInputRepresentation.Abstract : DcsInputRepresentation.Other;
    }

    // DECRQSS settings with a positive report; each has a "DCS:<payload>" catalogue entry.
    private static readonly string[] DecrqssReportPayloads = ["$qr", "$qs", "$qm", "$q q", "$q\"q", "$q*x"];

    private static string ExplainDcs(string original, DcsInputRepresentation representation)
    {
        // Each representation validates its complete framing independently. A rejected
        // form cannot fall through to a globally normalized positive alias.
        string description = SequenceTable["DCS"];
        if (TryGetDcsPayload(original, representation, out string payload))
        {
            if (DecrqssReportPayloads.Contains(payload, StringComparer.Ordinal))
                description = ContractSequenceTable["DCS:" + payload];
            // XTGETTCAP: which names are answered is the parser's capability table; the
            // catalogue entry describes the reply rules rather than one name.
            else if (payload.StartsWith("+q", StringComparison.Ordinal))
                description = ContractSequenceTable["DCS:+q"];
            // XTGETXRES: only the termName resource exists; the entry describes the reply rules.
            else if (payload.StartsWith("+Q", StringComparison.Ordinal))
                description = ContractSequenceTable["DCS:+Q"];
        }
        return "DCS: " + description;
    }

    private static bool TryGetDcsPayload(string original, DcsInputRepresentation representation, out string payload)
    {
        payload = "";
        if (representation == DcsInputRepresentation.Abstract)
        {
            // Only the explicit abstract catalogue identifier may omit framing.
            payload = original[3..].TrimStart(' ');
            return true;
        }
        string? framed = representation switch
        {
            DcsInputRepresentation.Raw => original,
            DcsInputRepresentation.Escaped => UnescapeQuery(original),
            DcsInputRepresentation.Textual => TextualFraming(original),
            _ => null,
        };
        if (framed is null) return false;
        int open = IntroducerLength(framed);
        int close = TerminatorLength(framed);
        if (open == 0 || close == 0 || framed.Length < open + close) return false;
        payload = framed[open..^close];
        return true;
    }

    // Seven-bit ESC P or C1 DCS; zero when the text does not start with either.
    private static int IntroducerLength(string framed)
    {
        if (framed.StartsWith("\x1bP", StringComparison.Ordinal)) return 2;
        return framed.StartsWith('\u0090') ? 1 : 0;
    }

    // Seven-bit ESC \\ or C1 ST; zero when the text does not end with either.
    private static int TerminatorLength(string framed)
    {
        if (framed.EndsWith("\x1b\\", StringComparison.Ordinal)) return 2;
        return framed.EndsWith('\u009c') ? 1 : 0;
    }

    private static string? TextualFraming(string original)
    {
        string rest = original[(original.StartsWith("ESC P", StringComparison.OrdinalIgnoreCase) ? 5 : 4)..];
        return rest.EndsWith("ESC\\", StringComparison.Ordinal) ? "\x1bP" + rest[..^4] + "\x1b\\" : null;
    }

    private static string? UnescapeQuery(string original)
    {
        // Explicitly escaped input accepts supported escaped ST spellings only;
        // actual control bytes belong to the raw representation.
        if (original.AsSpan().IndexOfAny('\x1b', '\u0090', '\u009c') >= 0) return null;
        string framed = original.Replace("\\x1b", "\x1b", StringComparison.OrdinalIgnoreCase)
            .Replace("\\e", "\x1b", StringComparison.OrdinalIgnoreCase);
        return framed.StartsWith("\x1bP", StringComparison.Ordinal) && framed.EndsWith("\x1b\\", StringComparison.Ordinal)
            ? framed : null;
    }

    private static string ExplainTertiaryDeviceAttributes(string prefix)
    {
        // The parser accepts omitted/numeric-zero Ps only, without lists/subparameters.
        return prefix.AsSpan(1).IndexOfAnyExcept('0') < 0
            ? "CSI sequence, final byte 'c': " + ContractSequenceTable["CSI:=c"]
            : "CSI tertiary device attributes: DA3 accepts only an omitted or zero single parameter; "
                + "Ntilde's parser ignores this form.";
    }

    /// <summary>Names the Partial rectangle contract only for up to four plain, possibly omitted borders.</summary>
    private static string ExplainRectangularErase(string parameters)
    {
        if (parameters.Count(c => c == ';') >= 4
            || parameters.Any(c => c != ';' && (c < '0' || c > '9')))
            return "CSI rectangular erase form: only up to four plain borders are admitted; Ntilde's parser ignores this form.";
        return "CSI sequence, final byte 'z': " + ContractSequenceTable["CSI:$z"];
    }

    /// <summary>DECCARA/DECRARA: plain semicolon-separated numbers only; subparameters are not part of either form.</summary>
    private static string ExplainRectangularAttributes(char finalByte, string parameters)
    {
        if (parameters.Any(c => c != ';' && (c < '0' || c > '9')))
            return "CSI rectangular attribute form: only plain semicolon-separated numbers are admitted; Ntilde's parser ignores this form.";
        return $"CSI sequence, final byte '{finalByte}': " + ContractSequenceTable[finalByte == 'r' ? "CSI:$r" : "CSI:$t"];
    }

    /// <summary>DECSACE: at most one plain numeric parameter.</summary>
    private static string ExplainAttributeChangeExtent(string parameters)
    {
        if (parameters.Any(c => c < '0' || c > '9'))
            return "CSI select-attribute-change-extent form: only one plain parameter is admitted; Ntilde's parser ignores this form.";
        return "CSI sequence, final byte 'x': " + ContractSequenceTable["CSI:*x"];
    }

    /// <summary>DECRQCRA: up to six plain, possibly omitted parameters; any other shape is ignored by the parser.</summary>
    private static string ExplainRectangleChecksum(string parameters)
    {
        if (parameters.Count(c => c == ';') >= 6
            || parameters.Any(c => c != ';' && (c < '0' || c > '9')))
            return "CSI rectangular checksum form: only up to six plain parameters are admitted; Ntilde's parser ignores this form.";
        return "CSI sequence, final byte 'y': " + ContractSequenceTable["CSI:*y"];
    }

    /// <summary>XTPUSHCOLORS and XTPOPCOLORS take plain parameters; XTREPORTCOLORS takes none or a single 0.</summary>
    private static string ExplainXtermColorStack(char finalByte, string parameters)
    {
        bool plain = parameters.All(c => c is ';' || (c >= '0' && c <= '9'));
        bool admitted = plain && (finalByte != 'R' || parameters.All(c => c == '0')); // the parser reads any run of zeros (00, 000) as the single parameter 0
        return admitted
            ? $"CSI sequence, final byte '{finalByte}': " + ContractSequenceTable["CSI:#" + finalByte]
            : $"CSI palette-stack form, final byte '{finalByte}': only plain parameters are admitted (none or 0 for the report); Ntilde's parser ignores this form.";
    }

    /// <summary>XTSAVE and XTRESTORE take plain parameters, each naming a DEC private mode.</summary>
    private static string ExplainXtermModeSave(char finalByte, string parameters)
    {
        bool plain = parameters.All(c => c is ';' || (c >= '0' && c <= '9'));
        return plain
            ? $"CSI sequence, final byte '{finalByte}': " + ContractSequenceTable["CSI:?" + finalByte]
            : $"CSI private-mode save/restore form, final byte '{finalByte}': only plain parameters are admitted; Ntilde's parser ignores this form.";
    }

    /// <summary>XTPUSHSGR takes plain parameters; XTPOPSGR takes none.</summary>
    private static string ExplainXtermSgrStack(char finalByte, string parameters)
    {
        bool plain = parameters.All(c => c is ';' || (c >= '0' && c <= '9'));
        bool admitted = plain && (finalByte == '{' || parameters.Length == 0);
        return admitted
            ? $"CSI sequence, final byte '{finalByte}': " + ContractSequenceTable["CSI:#" + finalByte]
            : $"CSI video-attribute-stack form, final byte '{finalByte}': only plain parameters are admitted (none for the pop); Ntilde's parser ignores this form.";
    }

    /// <summary>DECIC, DECDC, SL and SR: at most one plain numeric parameter; anything else is ignored by the parser.</summary>
    private static string ExplainColumnEdit(string key, char finalByte, string parameters)
    {
        if (parameters.Any(c => c < '0' || c > '9'))
            return "CSI column edit form: only one plain parameter is admitted; Ntilde's parser ignores this form.";
        return $"CSI sequence, final byte '{finalByte}': " + ContractSequenceTable[key];
    }

    /// <summary>Names the Partial DECFRA (up to five) or DECCRA (up to eight) plain-parameter contract; any other shape is ignored by the parser.</summary>
    private static string ExplainRectangleCopyFill(char finalByte, string parameters)
    {
        int limit = finalByte == 'x' ? 5 : 8;
        string form = finalByte == 'x' ? "fill" : "copy";
        if (parameters.Count(c => c == ';') >= limit
            || parameters.Any(c => c != ';' && (c < '0' || c > '9')))
            return $"CSI rectangular {form} form: only up to {limit} plain parameters are admitted; Ntilde's parser ignores this form.";
        return $"CSI sequence, final byte '{finalByte}': " + ContractSequenceTable["CSI:$" + finalByte];
    }

    /// <summary>
    /// XTMODKEYS (CSI &gt; Pp ; Pv m) and XTQMODKEYS (CSI ? Pp m), mirroring
    /// AnsiParser.HandleXtermModifyKeys: only resource 4 (modifyOtherKeys) is implemented, a set
    /// reads Pp ; Pv only, a parameterless set resets, colon sub-parameters are ignored whole, and
    /// queries for other resources stay silent.
    /// </summary>
    private static string ExplainXtermModifyKeys(char leader, string parameters)
    {
        string[] fields = parameters.Length == 0 ? [] : parameters.Split(';');
        if (parameters.Contains(':', StringComparison.Ordinal))
            return $"CSI {leader} ... m with ':' sub-parameters: xterm's key-modifier ignore-mask extension is not implemented; Ntilde's parser ignores the whole sequence (never SGR).";

        if (leader == '?')
        {
            return Array.IndexOf(fields, "4") >= 0
                ? "CSI sequence, final byte 'm': " + ContractSequenceTable["CSI:?4m"]
                : "CSI ? Pp m (XTQMODKEYS) for a key-modifier resource other than 4: not tracked by Ntilde; the parser ignores it with no reply (never SGR).";
        }

        if (fields.Length == 0 || fields[0] == "4")
            return "CSI sequence, final byte 'm': " + ContractSequenceTable["CSI:>4m"];
        return $"CSI > {fields[0]} ; Pv m (XTMODKEYS) for key-modifier resource {fields[0]}: only resource 4 (modifyOtherKeys) is implemented; Ntilde's parser ignores it (never SGR).";
    }

    private static string FormatCapabilityDescription(VtCapability capability)
    {
        string supportNote = capability.Support switch
        {
            VtSupport.Supported => string.Empty,
            VtSupport.Partial => " PARTIALLY supported by Ntilde.",
            VtSupport.Unsupported => " NOT currently handled by Ntilde's parser.",
            _ => throw new InvalidOperationException($"Unknown VT support state '{capability.Support}'."),
        };

        return $"{capability.Mnemonic} — {capability.Description}{supportNote}";
    }

    [McpServerTool(Name = "ntilde.generate_vt_test_plan"),
     Description("Generates a structured VT/ANSI test plan for a parser/rendering feature or sequence: cases to cover (parsing, state, reflow, edge cases), where tests live, and how to verify against conformance.")]
    public static string GenerateVtTestPlan(
        [Description("The VT feature or sequence under test, e.g. 'OSC 8 hyperlinks' or 'DECSTBM scroll region'.")] string feature)
    {
        feature ??= string.Empty;
        return $$"""
        # VT test plan: {{feature.Trim()}}

        ## Cases to cover
        - Happy path: well-formed sequence(s) produce the expected buffer/cursor state.
        - Parameter handling: default (omitted) params, multiple params, and clamped/oversized
          params (CSI numeric params are capped — see #124).
        - Split across writes: the sequence arrives in fragments across multiple Process() calls.
        - Malformed/partial: truncated or invalid sequences must not throw and must recover so
          following text renders (see AnsiParserHardeningTests).
        - Interaction with reflow: behavior survives a resize (lossless reflow invariant, #123).
        - Alt screen vs main screen, and scrollback, where relevant.

        ## Where tests live
        - Pure parser/buffer behavior → tests/Ntilde.VT.Tests/.
        - Replay/regression (real byte streams) → tests/Ntilde.App.Tests/ReplayTests/.
        - Reflow scenarios → tests/Ntilde.App.Tests/ReflowScenariosTests.cs and BufferTests/.

        ## Verification
        - Drive input via AnsiParser.Process and assert on TerminalBuffer state under the read lock.
        - Cross-check against ntilde.get_vt_conformance_summary for known gaps/expectations.
        - For hostile-input robustness, consider a case in the SharpFuzz harness (#124).
        """;
    }
}
