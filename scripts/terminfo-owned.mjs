#!/usr/bin/env node
// Trusted BCL-only launcher. Capture measured source bytes before importing any of them.
import { createHash } from 'node:crypto';
import { chmodSync, existsSync, lstatSync, mkdirSync, mkdtempSync, readFileSync, readdirSync, realpathSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';
const repo = resolve(dirname(fileURLToPath(import.meta.url)), '..');
const digest = bytes => createHash('sha256').update(bytes).digest('hex');
const coreGapsReferencePaths = Object.freeze({
    "core-icon-vt.cs": "src/Ntilde.VT/AnsiParser.Titles.cs",
    "core-icon-capture.cs": "src/Ntilde.App/AgentHost/AgentPaneMetadataCapture.cs",
    "core-icon-contract.cs": "src/Ntilde.AgentHost.Contracts/PaneMetadataContracts.cs",
    "core-icon-window.cs": "src/Ntilde.App/MainWindow.AgentMetadata.cs",
});
const oscTitleReferencePaths = Object.freeze({
    "osc-title-tab-labels.cs": "src/Ntilde.App/MainWindow.TabLabels.cs",
});
const insertReplaceReferencePaths = Object.freeze({
    'irm-vt-write.cs': 'src/Ntilde.VT/TerminalBuffer.WritePath.cs',
    'irm-vt-modes.cs': 'src/Ntilde.VT/ModeState.cs',
    'irm-vt-margins.cs': 'src/Ntilde.VT/TerminalBuffer.Margins.cs',
    'irm-observer-contract.cs': 'src/Ntilde.AgentHost.Contracts/BufferStateDto.cs',
});
const privateClipboardReferencePaths = Object.freeze({
    "clipboard-app-program.cs": "src/Ntilde.App/Program.cs",
    "clipboard-app.cs": "src/Ntilde.App/App.axaml.cs",
    "clipboard-private-mode.cs": "src/Ntilde.App/Shell/Clipboard/PrivateClipboardQaMode.cs",
    "clipboard-disposable-fixture.cs": "src/Ntilde.App/Shell/Clipboard/DisposableClipboardFixture.cs",
    "clipboard-main-window.cs": "src/Ntilde.App/MainWindow.ClipboardFixture.cs",
    "clipboard-main-window-resize.cs": "src/Ntilde.App/MainWindow.AgentResize.cs",
    "clipboard-pane.cs": "src/Ntilde.App/Controls/TerminalPane.Clipboard.cs",
    "clipboard-pane-session.cs": "src/Ntilde.App/Controls/TerminalPane.Session.cs",
    "clipboard-pane-lifecycle.cs": "src/Ntilde.App/Controls/TerminalPane.Lifecycle.cs",
    "clipboard-pane-settings.cs": "src/Ntilde.App/Controls/TerminalPane.axaml.cs",
    "clipboard-settings.cs": "src/Ntilde.App/Shell/TerminalSettings.cs",
    "clipboard-agent-service.cs": "src/Ntilde.App/AgentHost/AgentHostService.cs",
    "clipboard-agent-fixture.cs": "src/Ntilde.App/AgentHost/AgentHostService.ClipboardFixture.cs",
    "clipboard-agent-executor.cs": "src/Ntilde.App/AgentHost/IAgentActionExecutor.cs",
    "clipboard-contract.cs": "src/Ntilde.AgentHost.Contracts/ClipboardFixture.cs",
    "clipboard-session-contract.cs": "src/Ntilde.AgentHost.Contracts/SessionContracts.cs",
    "clipboard-agent-registration.cs": "src/Ntilde.App/AgentHost/AgentSessionRegistration.cs",
    "clipboard-vt-osc.cs": "src/Ntilde.VT/AnsiParser.Osc.cs",
    "clipboard-vt-csi.cs": "src/Ntilde.VT/AnsiParser.Csi.cs",
    "clipboard-agent-registry.cs": "src/Ntilde.App/AgentHost/AgentSessionRegistry.cs",
    "clipboard-agent-protocol.cs": "src/Ntilde.AgentHost.Contracts/AgentHostProtocol.cs"
});
// SGR-RGB render-resolution reference inputs (policy v9): the App-side resolved-color
// projection this batch measures, captured as nonexecuted reference bytes. Files the
// clipboard scope already captures are not duplicated: one byte set per file.
const sgrRgbReferencePaths = Object.freeze({
    "sgr-rgb-resolved-color-snapshot.cs": "src/Ntilde.App/AgentHost/ResolvedColorSnapshot.cs",
    "sgr-rgb-draw-operation.cs": "src/Ntilde.App/Shell/TerminalDrawOperation.cs",
    "sgr-rgb-render-snapshots.cs": "src/Ntilde.VT/RenderSnapshots.cs"
});
const cellSizeReferencePaths = Object.freeze({
    "cell-size-parser.cs": "src/Ntilde.VT/AnsiParser.CellSizeReports.cs",
    "cell-size-metrics.cs": "src/Ntilde.VT/CellSizeReportMetrics.cs",
    "cell-size-framing.cs": "src/Ntilde.VT/AnsiParser.cs",
    "cell-size-font.cs": "src/Ntilde.App/Shell/TerminalView.Fonts.cs",
    "cell-size-observer-contract.cs": "src/Ntilde.AgentHost.Contracts/PaneCellGeometry.cs"
});
/** Map admitted reference aliases or established script basenames without reading or executing them. */
const oscCwdReferencePaths = Object.freeze({
    'modern-osc7-cwd-tab-headers.cs': 'src/Ntilde.App/MainWindow.TabHeaders.cs',
});
function pathFor(root, file) {
    if (Object.hasOwn(oscCwdReferencePaths, file)) return join(root, oscCwdReferencePaths[file]);
    if (Object.hasOwn(cellSizeReferencePaths, file)) return join(root, cellSizeReferencePaths[file]);
    if (Object.hasOwn(coreGapsReferencePaths, file)) return join(root, coreGapsReferencePaths[file]);
    if (Object.hasOwn(oscTitleReferencePaths, file)) return join(root, oscTitleReferencePaths[file]);
    if (Object.hasOwn(insertReplaceReferencePaths, file)) return join(root, insertReplaceReferencePaths[file]);
    if (Object.hasOwn(privateClipboardReferencePaths, file)) return join(root, privateClipboardReferencePaths[file]);
    if (Object.hasOwn(sgrRgbReferencePaths, file)) return join(root, sgrRgbReferencePaths[file]);
    const relative = file === 'terminfo-owned-runner.mjs' ? file : 'terminfo/' + file;
    return join(root, 'scripts', relative);
}
const policy = 'readonly-owned-source-graph-v80';
const flashScope = {
    policy: 'readonly-owned-source-graph-osc555-v1',
    sources: {
        oscFlashContractSourceSha256: 'osc-flash-contract.mjs',
        oscFlashOwnedSourceSha256: 'osc-flash-owned.mjs',
        oscFlashWorkerSourceSha256: 'osc-flash-worker.mjs',
    },
    entry: 'osc-flash-owned.mjs',
};
const audioScope = {
    policy: 'readonly-owned-source-graph-osc440-v1',
    sources: {
        oscAudioContractSourceSha256: 'osc-audio-contract.mjs',
        oscAudioCaptureSourceSha256: 'osc-audio-capture.mjs',
        oscAudioNativeSourceSha256: 'osc-audio-tap.m',
        oscAudioOwnedSourceSha256: 'osc-audio-owned.mjs',
        oscAudioWorkerSourceSha256: 'osc-audio-worker.mjs',
    },
    entry: 'osc-audio-owned.mjs',
};
const blinkPolicy = 'readonly-owned-source-graph-v75';
function collectionForScope(suite, selected) {
    if (selected.policy === blinkPolicy) return { scope: suite.scope, workerFile: suite.workerFile, prefix: 'mblink-', Collection: suite.BlinkCollection, completeReceipt: suite.completeBlinkReceipt };
    return selected.baseline ? { ...suite, scope: suite.baselineScope } : suite;
}

const blinkSources = {
    modernBlinkSourceSha256: 'modern-blink.mjs',
    modernBlinkNativeSourceSha256: 'modern-blink-native.mjs',
    modernBlinkWindowSourceSha256: 'modern-blink-window.jxa',
    modernBlinkOwnedSourceSha256: 'modern-blink-owned.mjs',
    modernBlinkWorkerSourceSha256: 'modern-blink-worker.mjs',
};
const viewportPolicy = 'readonly-owned-source-graph-v76';
const viewportSources = {
    modernViewportSourceSha256: 'modern-viewport.mjs',
    modernViewportOwnedSourceSha256: 'modern-viewport-owned.mjs',
    modernViewportWorkerSourceSha256: 'modern-viewport-worker.mjs',
};
const oscTitlesSources = {
    modernOscTitlesSourceSha256: 'modern-osc-titles.mjs',
    modernOscTitlesOwnedSourceSha256: 'modern-osc-titles-owned.mjs',
    modernOscTitlesWorkerSourceSha256: 'modern-osc-titles-worker.mjs',
};
const oscCwdSources = {
    modernOscCwdSourceSha256: 'modern-osc7-cwd.mjs',
    modernOscCwdOwnedSourceSha256: 'modern-osc7-cwd-owned.mjs',
    modernOscCwdWorkerSourceSha256: 'modern-osc7-cwd-worker.mjs',
    modernOscCwdNativeSourceSha256: 'modern-osc7-cwd-native.swift',
    modernOscCwdTabHeadersSourceSha256: 'modern-osc7-cwd-tab-headers.cs',
};
const childEnvironmentSources = {
    modernChildEnvironmentSourceSha256: 'modern-child-environment.mjs',
    modernChildEnvironmentOwnedSourceSha256: 'modern-child-environment-owned.mjs',
    modernChildEnvironmentWorkerSourceSha256: 'modern-child-environment-worker.mjs',
};
const termFeaturesSources = {
    ...childEnvironmentSources,
    richTermFeaturesSourceSha256: 'rich-term-features.mjs',
    richTermFeaturesOwnedSourceSha256: 'rich-term-features-owned.mjs',
    richTermFeaturesWorkerSourceSha256: 'rich-term-features-worker.mjs',
};
const vendorEnvironmentSources = {
    ...childEnvironmentSources,
    richVendorEnvironmentSourceSha256: 'rich-vendor-environment.mjs',
    richVendorEnvironmentOwnedSourceSha256: 'rich-vendor-environment-owned.mjs',
    richVendorEnvironmentWorkerSourceSha256: 'rich-vendor-environment-worker.mjs',
};
const osc633MetadataSources = {
    osc633MetadataContractsSourceSha256: 'osc633-metadata-contracts.mjs',
    osc633MetadataOwnedSourceSha256: 'osc633-metadata-owned.mjs',
    osc633MetadataWorkerSourceSha256: 'osc633-metadata-worker.mjs',
};
const promptPartsSources = {
    ...osc633MetadataSources,
    promptPartsContractsSourceSha256: 'prompt-parts-contracts.mjs',
    promptPartsOwnedSourceSha256: 'prompt-parts-owned.mjs',
    promptPartsWorkerSourceSha256: 'prompt-parts-worker.mjs',
};
const sixelReportsSources = {
    sixelReportsContractsSourceSha256: 'sixel-reports-contracts.mjs',
    sixelReportsOwnedSourceSha256: 'sixel-reports-owned.mjs',
    sixelReportsWorkerSourceSha256: 'sixel-reports-worker.mjs',
};
const scrollSpeedScope = {
    policy: 'readonly-owned-source-graph-decsscls-v1',
    sources: {
        ...sixelReportsSources,
        scrollSpeedContractSourceSha256: 'decsscls-contract.mjs',
        scrollSpeedNativeSourceSha256: 'decsscls-native.mjs',
        scrollSpeedWindowSourceSha256: 'decsscls-window.swift',
        scrollSpeedOwnedSourceSha256: 'decsscls-owned.mjs',
        scrollSpeedWorkerSourceSha256: 'decsscls-worker.mjs',
    },
    entry: 'decsscls-owned.mjs',
};
const deviceIdentitySources = {
    ...sixelReportsSources,
    deviceIdentityContractsSourceSha256: 'device-identity-contracts.mjs',
    deviceIdentityMetadataSourceSha256: 'device-identity-metadata.mjs',
    deviceIdentityVersionReaderSourceSha256: 'device-identity-version.cs',
    deviceIdentityOwnedSourceSha256: 'device-identity-owned.mjs',
    deviceIdentityWorkerSourceSha256: 'device-identity-worker.mjs',
};
const osc701Sources = {
    ...deviceIdentitySources,
    osc701ContractsSourceSha256: 'osc701-contracts.mjs',
    osc701OwnedSourceSha256: 'osc701-owned.mjs',
    osc701WorkerSourceSha256: 'osc701-worker.mjs',
};
const osc702Sources = {
    ...deviceIdentitySources,
    osc702ContractsSourceSha256: 'osc702-contracts.mjs',
    osc702OwnedSourceSha256: 'osc702-owned.mjs',
    osc702WorkerSourceSha256: 'osc702-worker.mjs',
};
const deviceStateSources = {
    ...sixelReportsSources,
    deviceStateContractsSourceSha256: 'device-state-contracts.mjs',
    deviceStateOwnedSourceSha256: 'device-state-owned.mjs',
    deviceStateWorkerSourceSha256: 'device-state-worker.mjs',
};
const kittyColorStackSources = {
    ...sixelReportsSources,
    kittyColorStackContractsSourceSha256: 'kitty-color-stack-contracts.mjs',
    kittyColorStackOwnedSourceSha256: 'kitty-color-stack-owned.mjs',
    kittyColorStackWorkerSourceSha256: 'kitty-color-stack-worker.mjs',
};
const osc710Sources = {
    ...sixelReportsSources,
    osc710ContractsSourceSha256: 'osc710-contracts.mjs',
    osc710NativeSourceSha256: 'osc710-settings.swift',
    osc710OwnedSourceSha256: 'osc710-owned.mjs',
    osc710WorkerSourceSha256: 'osc710-worker.mjs',
};
const xtwinopsPixelsSources = {
    ...sixelReportsSources,
    modernBlinkWindowSourceSha256: 'modern-blink-window.jxa',
    xtwinopsPixelsContractsSourceSha256: 'xtwinops-pixels-contracts.mjs',
    xtwinopsPixelsFontSourceSha256: 'xtwinops-pixels-font.jxa',
    xtwinopsPixelsOwnedSourceSha256: 'xtwinops-pixels-owned.mjs',
    xtwinopsPixelsWorkerSourceSha256: 'xtwinops-pixels-worker.mjs',
};
const mok3Sources = {
    mok3ContractsSourceSha256: 'modify-other-keys-3-contracts.mjs',
    mok3OwnedSourceSha256: 'modify-other-keys-3-owned.mjs',
    mok3WorkerSourceSha256: 'modify-other-keys-3-worker.mjs',
};
const mok3Scope = { policy: 'readonly-owned-source-graph-modify-other-keys-3-v1', sources: mok3Sources, entry: mok3Sources.mok3OwnedSourceSha256 };
const fontLigatureSources = {
    fontLigaturesContractsSourceSha256: 'font-ligatures-contracts.mjs',
    fontLigaturesOwnedSourceSha256: 'font-ligatures-owned.mjs',
    fontLigaturesWorkerSourceSha256: 'font-ligatures-worker.mjs',
};
const osc66Sources = {
    osc66ContractsSourceSha256: 'osc66-contracts.mjs',
    osc66OwnedSourceSha256: 'osc66-owned.mjs',
    osc66WorkerSourceSha256: 'osc66-worker.mjs',
};
const kittyAggregateScope = {
    policy: 'readonly-owned-source-graph-kitty-aggregate-v2',
    sources: {
        kittyGraphicsOwnedSourceSha256: 'kitty-graphics-owned.mjs',
        kittyGraphicsWorkerSourceSha256: 'kitty-graphics-worker.mjs',
        kittyAggregateOwnedSourceSha256: 'kitty-aggregate-owned.mjs',
        kittyAggregateWorkerSourceSha256: 'kitty-aggregate-worker.mjs',
    },
    entry: 'kitty-aggregate-owned.mjs',
};
const kittyGraphicsSources = {
    kittyGraphicsOwnedSourceSha256: 'kitty-graphics-owned.mjs',
    kittyGraphicsWorkerSourceSha256: 'kitty-graphics-worker.mjs',
};
const unicodeRenderingSources = {
    unicodeRenderingContractsSourceSha256: 'unicode-rendering-contracts.mjs',
    unicodeRenderingOwnedSourceSha256: 'unicode-rendering-owned.mjs',
    unicodeRenderingWorkerSourceSha256: 'unicode-rendering-worker.mjs',
    unicodeWidthContractsSourceSha256: 'unicode-width-contracts.mjs',
};
const unicodeBoundarySources = {
    unicodeBoundaryContractsSourceSha256: 'unicode-boundary-contracts.mjs',
    unicodeBoundaryOwnedSourceSha256: 'unicode-boundary-owned.mjs',
    unicodeBoundaryWorkerSourceSha256: 'unicode-boundary-worker.mjs',
    unicodeWidthContractsSourceSha256: 'unicode-width-contracts.mjs',
};
const unicodeWidthSources = {
    unicodeWidthContractsSourceSha256: 'unicode-width-contracts.mjs',
    unicodeWidthOwnedSourceSha256: 'unicode-width-owned.mjs',
    unicodeWidthWorkerSourceSha256: 'unicode-width-worker.mjs',
};
const requestedScope = process.argv[6] === '--scope' ? process.argv[7] : null;
const scopes = {
    'modify-other-keys-3': mok3Scope,
    'modify-other-keys-3-baseline': { ...mok3Scope, baseline: true },
    'osc440': audioScope,
    'decsscls': scrollSpeedScope,
    'osc555': flashScope,
    'osc555-disabled': flashScope,
    'font-ligatures': { policy: 'readonly-owned-source-graph-font-ligatures-v1', sources: fontLigatureSources, entry: fontLigatureSources.fontLigaturesOwnedSourceSha256 },
    'prompt-parts': { policy: 'readonly-owned-source-graph-prompt-parts-v1', sources: promptPartsSources, entry: promptPartsSources.promptPartsOwnedSourceSha256 },
    'osc633-metadata': { policy: 'readonly-owned-source-graph-v86', sources: osc633MetadataSources, entry: osc633MetadataSources.osc633MetadataOwnedSourceSha256 },
    'kitty-color-stack': { policy: 'readonly-owned-source-graph-kitty-color-stack-v1',
        sources: kittyColorStackSources, entry: kittyColorStackSources.kittyColorStackOwnedSourceSha256 },
    'device-state': { policy: 'readonly-owned-source-graph-device-state-v1',
        sources: deviceStateSources, entry: deviceStateSources.deviceStateOwnedSourceSha256 },
    'osc701-locale': { policy: 'readonly-owned-source-graph-osc701-locale-v1',
        sources: osc701Sources, entry: osc701Sources.osc701OwnedSourceSha256 },
    'osc702-version': { policy: 'readonly-owned-source-graph-osc702-version-v1',
        sources: osc702Sources, entry: osc702Sources.osc702OwnedSourceSha256 },
    'device-identity': { policy: 'readonly-owned-source-graph-device-identity-v1',
        sources: deviceIdentitySources, entry: deviceIdentitySources.deviceIdentityOwnedSourceSha256 },
    'osc710-font-normal': { policy: 'readonly-owned-source-graph-osc710-font-normal-v1',
        sources: osc710Sources, entry: osc710Sources.osc710OwnedSourceSha256 },
    'xtwinops-pixels': { policy: 'readonly-owned-source-graph-xtwinops-pixels-v1',
        sources: xtwinopsPixelsSources, entry: xtwinopsPixelsSources.xtwinopsPixelsOwnedSourceSha256 },
    'sixel-reports': { policy: 'readonly-owned-source-graph-v85', sources: sixelReportsSources, entry: sixelReportsSources.sixelReportsOwnedSourceSha256 },
    'osc66': { policy: 'readonly-owned-source-graph-v84', sources: osc66Sources, entry: osc66Sources.osc66OwnedSourceSha256 },
    'kitty-aggregate': kittyAggregateScope,
    'kitty-graphics': { policy: 'readonly-owned-source-graph-v83', sources: kittyGraphicsSources, entry: kittyGraphicsSources.kittyGraphicsOwnedSourceSha256 },
    'unicode-rendering': { policy: 'readonly-owned-source-graph-unicode-rendering-v1',
        sources: unicodeRenderingSources, entry: unicodeRenderingSources.unicodeRenderingOwnedSourceSha256 },
    'unicode-width-rendering': { policy: 'readonly-owned-source-graph-unicode-width-rendering-v1',
        sources: { ...unicodeRenderingSources,
            unicodeBoundaryContractsSourceSha256: 'unicode-boundary-contracts.mjs',
            unicodeWidthRenderingContractsSourceSha256: 'unicode-width-rendering-contracts.mjs',
            unicodeWidthRenderingOwnedSourceSha256: 'unicode-width-rendering-owned.mjs',
            unicodeWidthRenderingWorkerSourceSha256: 'unicode-width-rendering-worker.mjs',
        }, entry: 'unicode-width-rendering-owned.mjs' },
    'emoji-presentation': { policy: 'readonly-owned-source-graph-emoji-presentation-v1',
        sources: { ...unicodeRenderingSources,
            emojiPresentationContractsSourceSha256: 'emoji-presentation-contracts.mjs',
            emojiPresentationOwnedSourceSha256: 'emoji-presentation-owned.mjs',
            emojiPresentationWorkerSourceSha256: 'emoji-presentation-worker.mjs',
        }, entry: 'emoji-presentation-owned.mjs' },
    'unicode-boundaries': { policy: 'readonly-owned-source-graph-v82', sources: unicodeBoundarySources, entry: unicodeBoundarySources.unicodeBoundaryOwnedSourceSha256 },
    'unicode-width': { policy: 'readonly-owned-source-graph-v81', sources: unicodeWidthSources, entry: unicodeWidthSources.unicodeWidthOwnedSourceSha256 },
    'modern-blink': { policy: blinkPolicy, sources: blinkSources, entry: blinkSources.modernBlinkOwnedSourceSha256 },
    'modern-viewport': { policy: viewportPolicy, sources: viewportSources, entry: viewportSources.modernViewportOwnedSourceSha256 },
    'modern-osc-titles': { policy: 'readonly-owned-source-graph-v77', sources: oscTitlesSources, entry: oscTitlesSources.modernOscTitlesOwnedSourceSha256 },
    'rich-term-features': { policy: 'readonly-owned-source-graph-rich-term-features-v1',
        sources: termFeaturesSources, entry: termFeaturesSources.richTermFeaturesOwnedSourceSha256 },
    'rich-vendor-environment': { policy: 'readonly-owned-source-graph-rich-vendor-environment-v1',
        sources: vendorEnvironmentSources, entry: vendorEnvironmentSources.richVendorEnvironmentOwnedSourceSha256 },
    'modern-child-environment': { policy: 'readonly-owned-source-graph-v79', sources: childEnvironmentSources, entry: childEnvironmentSources.modernChildEnvironmentOwnedSourceSha256 },
    'modern-osc7-cwd': { policy: 'readonly-owned-source-graph-v78', sources: oscCwdSources, entry: oscCwdSources.modernOscCwdOwnedSourceSha256 },
};
const focusedScope = Object.hasOwn(scopes, requestedScope) ? scopes[requestedScope] : null;
const focusedSuiteKey = Symbol.for('ntilde.terminfo.focusedSuite');
// The desktop lease helper is the second reviewed pure bootstrap dependency (BCL imports only). It lives outside the measured
// source graph, so the policy above does not change for it; its exact bytes are pinned here and loaded only when the runner asks for the lease.
const desktopLockSha256 = '8accbf57e073b296187df13e37eeaf5285777ecf3debd40ab0dcb0535d3ad7dd';
const desktopLeaseKey = Symbol.for('ntilde.terminfo.desktopLease');
async function loadDesktopLock() {
    const path = join(repo, 'scripts/terminfo/desktop-lock.mjs');
    const info = lstatSync(path);
    if (!info.isFile() || info.isSymbolicLink()) throw new Error('Expected a regular desktop lock helper.');
    // Pinned over the LF form so a CRLF checkout (core.autocrlf) names the same bytes; the LF form is also what is imported.
    const bytes = Buffer.from(readFileSync(path, 'utf8').replaceAll('\r\n', '\n'));
    if (digest(bytes) !== desktopLockSha256) throw new Error('Missing or changed trusted desktop lock helper.');
    return import('data:text/javascript;base64,' + bytes.toString('base64'));
}
function setDirectoryModes(root, mode) {
    for (const entry of readdirSync(root, { withFileTypes: true })) if (entry.isDirectory()) setDirectoryModes(join(root, entry.name), mode);
    chmodSync(root, mode);
}
function removeSnapshot(root) {
    if (!root || !existsSync(root)) return;
    if (!lstatSync(root).isDirectory() || lstatSync(root).isSymbolicLink()) { rmSync(root, { force: true }); return; }
    setDirectoryModes(root, 0o700);
    rmSync(root, { recursive: true, force: true });
}
// The scanner is the sole reviewed pure bootstrap dependency; import only these verified captured bytes.
const sourceScannerSha256 = '27737137fc22aa080b671153573a1f0741ba136fc7e35c0db39b6a3849fda6fd';
async function checkCapturedImports(sources) {
    const scanner = sources.get('source-imports.mjs');
    if (!scanner || digest(scanner) !== sourceScannerSha256) throw new Error('Missing or changed trusted source scanner.');
    const { literalImports } = await import('data:text/javascript;base64,' + scanner.toString('base64'));
    for (const [file, bytes] of sources) {
        if (!file.endsWith('.mjs')) continue;
        for (const target of literalImports(bytes.toString())) {
            if (/^node:[a-z][a-z0-9_/-]*$/.test(target)) continue;
            if (!/^\.\/(?:terminfo\/)?[a-z][a-z0-9-]*\.mjs$/.test(target) || !sources.has(target.split('/').at(-1)))
                throw new Error('Source dependency outside captured scope before import: ' + target);
        }
    }
}
/** Copy regular fixed-scope inputs into an exclusive read-only tree, hash its manifest and check literal dependencies before execution. */
async function capture(root) {
    const original = readFileSync(join(repo, 'scripts/terminfo/owned-source-inventory.json'));
    const inventory = JSON.parse(original);
    if (focusedScope) Object.assign(inventory, focusedScope.sources);
    const input = focusedScope ? Buffer.from(JSON.stringify(inventory, null, 2) + '\n') : original;
    const hashes = {}, sources = new Map();
    if (inventory.runnerSourceSha256 !== 'terminfo-owned-runner.mjs' || inventory.sourceInventorySha256 !== 'owned-source-inventory.json') throw new Error('Invalid source inventory.');
    for (const [key, file] of Object.entries(inventory)) {
        if (!/^[a-zA-Z][a-zA-Z0-9]*Sha256$/.test(key) || (!/^[a-z][a-z0-9-]*\.(?:mjs|json)$/.test(file)
            && file !== audioScope.sources.oscAudioNativeSourceSha256 && file !== scrollSpeedScope.sources.scrollSpeedWindowSourceSha256
            && file !== blinkSources.modernBlinkWindowSourceSha256 && file !== oscCwdSources.modernOscCwdNativeSourceSha256
            && file !== deviceIdentitySources.deviceIdentityVersionReaderSourceSha256 && file !== osc710Sources.osc710NativeSourceSha256
            && file !== xtwinopsPixelsSources.xtwinopsPixelsFontSourceSha256 && !Object.hasOwn(oscCwdReferencePaths, file)
            && !Object.hasOwn(coreGapsReferencePaths, file) && !Object.hasOwn(oscTitleReferencePaths, file) && !Object.hasOwn(insertReplaceReferencePaths, file) && !Object.hasOwn(privateClipboardReferencePaths, file) && !Object.hasOwn(sgrRgbReferencePaths, file) && !Object.hasOwn(cellSizeReferencePaths, file))) throw new Error('Invalid source inventory entry.');
        const source = pathFor(repo, file), info = lstatSync(source);
        if (!info.isFile() || info.isSymbolicLink()) throw new Error('Expected a regular source file.');
        const bytes = file === 'owned-source-inventory.json' ? input : readFileSync(source);
        const target = pathFor(root, file); mkdirSync(dirname(target), { recursive: true, mode: 0o700 });
        writeFileSync(target, bytes, { flag: 'wx', mode: 0o400 }); hashes[key] = digest(bytes); sources.set(file, bytes);
    }
    const manifest = Buffer.from(JSON.stringify({ schemaVersion: 1, policy: focusedScope?.policy ?? policy, hashes }, null, 2) + '\n');
    writeFileSync(join(root, 'source-snapshot.json'), manifest, { flag: 'wx', mode: 0o400 });
    setDirectoryModes(root, 0o500);
    await checkCapturedImports(sources);
    return digest(manifest);
}
/** Release the lease only after the runner reported no launch or verified cleanup; otherwise keep it held and say so loudly. */
function settleDesktopLease(broker) {
    const outcome = broker?.finish();
    if (!outcome?.held) return;
    if (outcome.released) { console.error('[terminfo-owned] desktop lease ' + outcome.leaseId + ' released after verified cleanup.'); return; }
    process.exitCode = 1;
    console.error('[terminfo-owned] DESKTOP LOCK RETAINED (lease ' + outcome.leaseId + (outcome.retained ? ': launch or cleanup is unverified' : '') + (outcome.error ? '; ' + outcome.error : '')
        + '). No other collection may start. Inspect: node scripts/terminfo-desktop-lock.mjs status');
}
/** Import only the verified captured runner; restore environment/signal handlers and retire the snapshot on every exit. */
async function launch() {
    let root, interrupted, broker;
    const note = signal => { interrupted ??= signal; process.env.NTILDE_TERMINFO_PENDING_SIGNAL = signal; };
    const onInt = () => note('SIGINT'), onTerm = () => note('SIGTERM'), onHup = () => note('SIGHUP');
    // Persistent until after the desktop lease is released or deliberately retained: a late signal must not kill the process mid-cleanup.
    process.on('SIGINT', onInt); process.on('SIGTERM', onTerm); process.on('SIGHUP', onHup);
    const names = ['NTILDE_TERMINFO_ORIGINAL_REPO', 'NTILDE_TERMINFO_SOURCE_SNAPSHOT', 'NTILDE_TERMINFO_SOURCE_SNAPSHOT_SHA256', 'NTILDE_TERMINFO_PENDING_SIGNAL'];
    const previous = names.map(name => [name, process.env[name]]);
    try {
        root = realpathSync(mkdtempSync(join(tmpdir(), 'ntilde-owned-sources-')));
        const sha256 = await capture(root);
        if (interrupted) throw new Error('Interrupted by ' + interrupted + '.');
        process.env.NTILDE_TERMINFO_ORIGINAL_REPO = repo;
        process.env.NTILDE_TERMINFO_SOURCE_SNAPSHOT = root;
        process.env.NTILDE_TERMINFO_SOURCE_SNAPSHOT_SHA256 = sha256;
        delete process.env.NTILDE_TERMINFO_PENDING_SIGNAL;
        // Lazy and single-use: only the runner's first desktop-affecting step takes the lease. Help and refused invocations never do.
        globalThis[desktopLeaseKey] = Object.freeze({ async acquire() {
            const { createDesktopLeaseBroker, desktopLockWaitMs } = await loadDesktopLock();
            broker = createDesktopLeaseBroker({ entrypoint: 'terminfo-owned.mjs', worktree: repo, waitMs: desktopLockWaitMs(), aborted: () => interrupted !== undefined });
            return broker.acquire();
        } });
        if (focusedScope) {
            const suite = await import(pathToFileURL(pathFor(root, focusedScope.entry)).href);
            globalThis[focusedSuiteKey] = collectionForScope(suite.selectScope?.(requestedScope) ?? suite, focusedScope);
        }
        await import(pathToFileURL(pathFor(root, 'terminfo-owned-runner.mjs')).href);
        if (interrupted) process.exitCode = 1;
    } finally {
        try { removeSnapshot(root); }
        finally {
            try { settleDesktopLease(broker); }
            finally { delete globalThis[desktopLeaseKey]; delete globalThis[focusedSuiteKey]; }
            process.removeListener('SIGINT', onInt); process.removeListener('SIGTERM', onTerm); process.removeListener('SIGHUP', onHup);
            for (const [name, value] of previous) { if (value === undefined) delete process.env[name]; else process.env[name] = value; }
        }
    }
}

try { await launch(); }
catch (error) { console.error('[terminfo-owned] ' + error.message); process.exitCode = 1; }

