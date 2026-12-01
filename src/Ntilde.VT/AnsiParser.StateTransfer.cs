using System;
using System.Collections.Generic;

namespace Ntilde.VT
{
    public partial class AnsiParser
    {
        /// <summary>
        /// Captures every field that survives a <see cref="Process"/> call, so another parser can
        /// resume this one's position in the stream - mid-CSI, mid-OSC, mid-kitty-payload, mid
        /// charset designation. Byte-oriented callers also capture <see cref="PendingOutputBytes"/>
        /// in the enclosing terminal snapshot so the decoder can resume at that cut.
        /// </summary>
        public AnsiParserState ExportState()
        {
            SixelCellSize? size = SixelCellSizeOverride;
            if (_buffer.NativeSixelBudget is not null) TerminalBuffer.RequireNativeSixelMetrics(size);
            var state = new AnsiParserState
            {
                SixelCellWidthPx = size?.WidthPx,
                SixelCellHeightPx = size?.HeightPx,
                State = (int)_state,
                EscapeSpacePending = _escapeSpacePending,
                EscapeSpaceHasExtraIntermediate = _escapeSpaceHasExtraIntermediate,
                Send8BitControls = _send8BitControls,
                Vt100ControlMode = _vt100ControlMode,
                Vt52Graphics = _vt52Graphics,
                Vt52AddressRow = _vt52AddressRow,
                CsiParams = new string(_paramBuffer, 0, _paramLen),
                CsiTruncated = _csiTruncated,
                OscBuffer = new string(_oscStringBuffer.ToArray()),
                OscTruncated = _state is State.Osc or State.OscEsc ? _oscTruncated : null,
                ApcBuffer = new string(_apcStringBuffer.ToArray()),
                DcsBuffer = new string(_dcsStringBuffer.ToArray()),
                DcsTruncated = _dcsTruncated,
                KittyPayload = _kittyPayloadBuffer.ToString(),
                KittyPayloadOverflow = _kittyPayloadOverflow,
                KittyPendingParams = new Dictionary<string, string>(_kittyPendingParams),
                ITerm2Multipart = ExportITerm2Multipart(),
                Charsets = new int[4],
                Gl = _gl,
                Gr = _gr,
                SingleShift = _singleShift,
                PendingCharset96 = _pendingCharset96,
                NationalCharset = _nationalCharset,
                OutputCoding = (int)_outputCoding,
                PendingCharsetSlot = _pendingCharsetSlot,
                SwallowNextNewline = _swallowNextNewline,
                VerticalOffset = _verticalOffset,
                LastGraphicChar = _lastGraphicChar?.ToString(),
                InBandResizeReportsEnabled = _inBandResizeReportsEnabled,
                ColorSchemeReportsEnabled = _colorSchemeReportsEnabled,
                WindowTitle = _windowTitle,
                IconName = _iconName,
                TitleStack = ExportTitleStack(),
                PendingNotifications = ExportPendingOsc99(),
                ContextStack = ExportContextStack(),
                EndedContexts = ExportEndedContexts(),
                PendingTextLength = _textBuffer.Length,
            };

            for (int i = 0; i < 4; i++)
            {
                state.Charsets[i] = (int)_charsets[i];
            }

            return state;
        }

        /// <summary>
        /// Adopts <paramref name="state"/> wholesale. The caller is responsible for having
        /// constructed this parser with the same <c>forceConPtyFiltering</c> as the exporter and
        /// for importing the matching <see cref="TerminalStateSnapshot"/> into this parser's
        /// buffer - the two halves are only meaningful together.
        /// </summary>
        public void ImportState(AnsiParserState state)
        {
            ArgumentNullException.ThrowIfNull(state);
            ValidateParserState(state);
            _recordedColumnResizes?.Clear();
            ClearVsCodeCommandLine();

            // The snapshot's unfinished OSC 99 notifications replace any this parser already holds: they belong to the output the import replaces and
            // must not merge with later chunks of a notification that reuses their id.
            ImportPendingOsc99(state.PendingNotifications);

            // Contexts are replaced the same way: the import replaces the output they described.
            ImportContexts(state.ContextStack, state.EndedContexts);

            _state = (State)state.State;
            bool inVt52 = _buffer.Modes.IsVt52;
            if (inVt52
                ? _state is not (State.Normal or State.Esc or State.CodingSystem or State.Vt52AddressRow or State.Vt52AddressColumn)
                : _state is State.Vt52AddressRow or State.Vt52AddressColumn)
                _state = State.Normal;
            _escapeSpacePending = _state == State.Esc && state.EscapeSpacePending;
            _escapeSpaceHasExtraIntermediate = _escapeSpacePending && state.EscapeSpaceHasExtraIntermediate;
            _vt100ControlMode = state.Vt100ControlMode;
            _vt52Graphics = inVt52 && state.Vt52Graphics;
            _vt52AddressRow = _state == State.Vt52AddressColumn ? state.Vt52AddressRow : 0;
            _send8BitControls = !_vt100ControlMode && !inVt52 && state.Send8BitControls;

            // The counts half of StateTransferValidation's rule: a parameter run longer than this
            // build's cap is truncated exactly where the accumulation path would have truncated
            // it, and the truncation is latched so the surviving prefix is not mistaken for a
            // complete, classifiable CSI.
            int csiLen = StateTransferValidation.ClampCount(state.CsiParams.Length, MaxCsiParamChars);
            EnsureParamCapacity(csiLen);
            state.CsiParams.AsSpan(0, csiLen).CopyTo(_paramBuffer);
            _paramLen = csiLen;
            _csiTruncated = state.CsiTruncated || csiLen < state.CsiParams.Length;

            // The same half of the rule, applied to the string accumulators. The cap is a
            // property of this parser, not of the payload: a snapshot from a source configured
            // with a larger ceiling - or an IPC payload that simply claims one - must not leave
            // this parser holding an accumulator it could never have filled, because the next
            // terminator would then dispatch (and, for an image, allocate and decode) a payload
            // its own accumulation path would have stopped short of.
            int stringCap = Math.Max(0, MaxStringSequenceChars);
            ImportStringAccumulator(_oscStringBuffer, state.OscBuffer, stringCap);
            // Legacy state cannot prove that an unfinished OSC prefix is complete.
            _oscTruncated = (_state is State.Osc or State.OscEsc)
                && (state.OscTruncated != false || state.OscBuffer.Length > stringCap);
            ImportStringAccumulator(_apcStringBuffer, state.ApcBuffer, stringCap);
            ImportStringAccumulator(_dcsStringBuffer, state.DcsBuffer, stringCap);
            // An old snapshot cannot prove an in-flight DCS prefix complete. Keep image
            // decoding compatible, but retain lost/unknown input for future query dispatch.
            _dcsTruncated = (state.DcsTruncated ?? (_state is State.Dcs or State.DcsEsc))
                || state.DcsBuffer.Length > stringCap;

            // The kitty accumulator overflows differently, and is mirrored differently: the live
            // path does not truncate on the chunk that would exceed the cap, it latches
            // _kittyPayloadOverflow and *frees* the buffer, so the terminator skips a payload it
            // knows is undecodable. A latched overflow therefore always pairs with an empty
            // buffer, and an over-cap payload is turned into that pair rather than trimmed.
            bool kittyOverflow = state.KittyPayloadOverflow || state.KittyPayload.Length > stringCap;
            _kittyPayloadBuffer.Clear();
            if (!kittyOverflow)
            {
                _kittyPayloadBuffer.Append(state.KittyPayload);
            }

            _kittyPayloadOverflow = kittyOverflow;
            _kittyPendingParams = new Dictionary<string, string>(state.KittyPendingParams);
            ImportITerm2Multipart(state.ITerm2Multipart);

            for (int i = 0; i < _charsets.Length; i++)
            {
                _charsets[i] = (Charset)state.Charsets[i];
            }

            SixelCellSizeOverride = state.SixelCellWidthPx is float width && state.SixelCellHeightPx is float height ? new SixelCellSize(width, height) : null;
            _gl = state.Gl;
            _pendingCharsetSlot = state.PendingCharsetSlot;
            _pendingCharset96 = _state == State.Charset && state.PendingCharset96;
            _gr = state.Gr;
            _singleShift = state.SingleShift;
            _nationalCharset = state.NationalCharset;
            _outputCoding = (OutputCoding)state.OutputCoding;
            _swallowNextNewline = state.SwallowNextNewline;
            _verticalOffset = state.VerticalOffset;
            _lastGraphicChar = string.IsNullOrEmpty(state.LastGraphicChar) ? null : state.LastGraphicChar[0];
            _inBandResizeReportsEnabled = state.InBandResizeReportsEnabled;
            _colorSchemeReportsEnabled = state.ColorSchemeReportsEnabled;
            RefreshColorScheme(notify: false);
            ImportTitleState(state);

            // Deliberately not restored: the text-batching buffer (always empty between Process()
            // calls - AnsiParserStateTests asserts it) and the per-batch cursor-visibility flags
            // (reset inside Process()). The hyperlink interning registry is not in
            // AnsiParserState either, but it is not simply dropped: see
            // <see cref="SeedHyperlinkRegistry"/>, which the caller invokes with the instances
            // TerminalBuffer.ImportState rebuilt.
            _textBuffer.Clear();
            _sawCursorHideInBatch = false;
            _sawCursorShowAfterHideInBatch = false;
        }

        /// <summary>
        /// Re-seeds the OSC 8 interning registry with the link identities
        /// <see cref="TerminalBuffer.ImportState"/> rebuilt, so an <c>id=</c> the restored cells
        /// already carry resolves to those same instances when the tail re-references it.
        /// </summary>
        /// <remarks>
        /// <para>
        /// Call after both halves of the transfer: <c>buffer.ImportState(snapshot)</c> hands back
        /// the array, <c>parser.ImportState(snapshot.Parser)</c> restores the parse position, and
        /// this closes the gap between them. Skipping it is not a crash but a silent grouping bug:
        /// a later <c>OSC 8 ;id=alpha;...</c> finds an empty registry, mints a fresh
        /// <see cref="Links.Hyperlink"/>, and the cells it writes stop grouping with the restored
        /// ones that were the same anchor.
        /// </para>
        /// <para>
        /// A separate call rather than a field of <see cref="AnsiParserState"/>: putting the
        /// registry in the payload would give link identity two independent sources - the parser's
        /// table and the buffer's - which would mint different instances for the same (URI, id)
        /// and reintroduce the same bug from the other side. Seeding from the buffer's rebuilt
        /// table keeps one source of identity, which is what the design rests on.
        /// </para>
        /// </remarks>
        /// <param name="links">
        /// The identity table from <see cref="TerminalBuffer.ImportState"/>. Entries without an
        /// explicit <c>id</c> are ignored, because those are never interned.
        /// </param>
        public void SeedHyperlinkRegistry(IReadOnlyList<Links.Hyperlink>? links) =>
            _hyperlinks.SeedInterned(links);

        /// <summary>
        /// Refuses a parser state this build cannot resume from, before any field is written.
        /// </summary>
        /// <remarks>
        /// <para>
        /// The structure half of <see cref="StateTransferValidation"/>'s rule, applied to the one
        /// payload in the transfer whose fields are almost all indices rather than sizes.
        /// <c>_state</c> chooses a branch of the escape state machine; <c>_gl</c> and
        /// <c>_pendingCharsetSlot</c> index <see cref="_charsets"/>; the charset ordinals choose a
        /// glyph mapping. None of those has a meaningful clamp, and none of them fails where it is
        /// set: an out-of-range <c>_gl</c> throws <see cref="IndexOutOfRangeException"/> on the
        /// next printable character, arbitrarily far from the import that caused it.
        /// </para>
        /// <para>
        /// The null checks are here for the same reason. The state object is deserialized, so a
        /// payload that simply omits <c>"csi"</c> or <c>"kitty_params"</c> produces nulls that
        /// would surface as a <see cref="NullReferenceException"/> from inside the import.
        /// </para>
        /// <para>
        /// Internal so <see cref="TerminalStateTransfer.Restore"/> can preflight it
        /// on <see cref="TerminalStateSnapshot.Parser"/> before the buffer is resized or imported.
        /// <see cref="ImportState"/> still calls it too - that is deliberate belt-and-braces, since
        /// <see cref="ImportState"/> is public and independently callable.
        /// </para>
        /// </remarks>
        internal void ValidateParserState(AnsiParserState state)
        {
            ArgumentNullException.ThrowIfNull(state);
            if (_buffer.NativeSixelBudget is not null)
                TerminalBuffer.RequireNativeSixelMetrics(state.SixelCellWidthPx is float nativeWidth && state.SixelCellHeightPx is float nativeHeight
                    ? new SixelCellSize(nativeWidth, nativeHeight) : null);
            if (state.SixelCellWidthPx.HasValue != state.SixelCellHeightPx.HasValue ||
                (state.SixelCellWidthPx is float width && (!float.IsFinite(width) || width <= 0)) ||
                (state.SixelCellHeightPx is float height && (!float.IsFinite(height) || height <= 0)))
                throw StateTransferValidation.Reject("SIXEL cell metrics", "must be an absent pair or two finite positive values");
            StateTransferValidation.RequirePresent(state.CsiParams, "parser CSI run");
            StateTransferValidation.RequirePresent(state.OscBuffer, "parser OSC accumulator");
            StateTransferValidation.RequirePresent(state.ApcBuffer, "parser APC accumulator");
            StateTransferValidation.RequirePresent(state.DcsBuffer, "parser DCS accumulator");
            StateTransferValidation.RequirePresent(state.KittyPayload, "parser kitty payload");
            Dictionary<string, string> kittyParams = StateTransferValidation.RequirePresent(
                state.KittyPendingParams, "parser kitty parameters");
            foreach (KeyValuePair<string, string> entry in kittyParams)
            {
                // The accumulation path only ever stores a parsed substring or the literal "1",
                // so a null value is a state no stream could produce - and one that reaches
                // HandleKitty's ParseDimension/TryParse calls rather than failing here.
                StateTransferValidation.RequirePresent(
                    entry.Value, $"parser kitty parameter '{entry.Key}'");
                if (!IsBoundedKittyControl(entry.Key, entry.Value))
                    throw StateTransferValidation.Reject("parser kitty parameters", "keys and values exceed protocol bounds");
            }

            ValidateITerm2Multipart(state.ITerm2Multipart);
            ValidatePendingOsc99(state.PendingNotifications);
            ValidateContexts(state.ContextStack, state.EndedContexts);
            StateTransferValidation.RequirePresent(state.Charsets, "parser charset designations");
            if (state.TitleStack is { } titleStack)
            {
                // Depth and length are clamped on import, like the accumulators; a null entry is
                // a shape no stream could produce.
                foreach (SavedTitleEntry entry in titleStack)
                    StateTransferValidation.RequirePresent(entry, "parser title-stack entry");
            }

            // Enum.IsDefined rather than a hand-written upper bound: a bound spelled as a constant
            // goes stale the moment a state is appended to the enum, and the failure mode is a
            // legitimate payload being refused.
            if (!Enum.IsDefined((State)state.State))
            {
                throw StateTransferValidation.Reject(
                    "parser state-machine position", $"state={state.State} is not a defined position");
            }

            if (state.Charsets.Length != _charsets.Length)
            {
                throw StateTransferValidation.Reject(
                    "parser charset designations",
                    $"{state.Charsets.Length} slots, expected {_charsets.Length}");
            }

            for (int i = 0; i < state.Charsets.Length; i++)
            {
                if (!Enum.IsDefined((Charset)state.Charsets[i]))
                {
                    throw StateTransferValidation.Reject(
                        "parser charset designation",
                        $"G{i}={state.Charsets[i]} is not a defined charset");
                }
            }

            StateTransferValidation.RequireInRange(state.Vt52AddressRow, 0, 0x7f, "parser VT52 address row");
            StateTransferValidation.RequireInRange(state.Gl, 0, _charsets.Length - 1, "parser GL slot");
            StateTransferValidation.RequireInRange(state.Gr, 0, _charsets.Length - 1, "parser GR slot");
            ValidateSingleShift(state.SingleShift);
            if (!Enum.IsDefined((OutputCoding)state.OutputCoding))
                throw StateTransferValidation.Reject("output coding", "unknown coding system");
            StateTransferValidation.RequireInRange(
                state.PendingCharsetSlot, -1, _charsets.Length - 1, "parser pending charset slot");
        }

        /// <summary>
        /// Grows <see cref="_paramBuffer"/> to hold at least <paramref name="length"/> chars, never
        /// past <see cref="MaxCsiParamChars"/> - the same ceiling
        /// <c>EnsureCsiParamCapacity</c> enforces on the accumulation path, so an imported run
        /// cannot buy a buffer a parsed one could not.
        /// </summary>
        /// <summary>
        /// Replaces one <c>OSC</c>/<c>APC</c>/<c>DCS</c> accumulator with at most
        /// <paramref name="cap"/> characters of <paramref name="value"/> - the same ceiling the
        /// three <c>if (buffer.Count &lt; MaxStringSequenceChars)</c> guards in <c>Process</c>
        /// enforce while accumulating, so an imported accumulator cannot hold what a parsed one
        /// could not.
        /// </summary>
        private static void ImportStringAccumulator(List<char> destination, string value, int cap)
        {
            int length = StateTransferValidation.ClampCount(value.Length, cap);
            destination.Clear();
            destination.EnsureCapacity(length);
            for (int i = 0; i < length; i++)
            {
                destination.Add(value[i]);
            }
        }

        private void EnsureParamCapacity(int length)
        {
            if (_paramBuffer.Length < length)
            {
                _paramBuffer = new char[Math.Min(
                    MaxCsiParamChars, Math.Max(length, _paramBuffer.Length * 2))];
            }
        }
    }
}
