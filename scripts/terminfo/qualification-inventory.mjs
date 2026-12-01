// Reproducible inventory of the terminfo.dev@4.0.0 benchmark IDs that carry retained owned effect evidence.
//
// Everything here is derived from the merged contract modules and the retained publications under docs/qa/terminfo; no
// total is hand-written. A claim only counts as qualified when its suite's trusted rederivation (the suite's publication
// test, which rebuilds the retained report from the retained journals and compares it byte for byte) passed. The inventory
// is read-only over historical evidence: it never rewrites a grade, publication, journal, receipt or source policy.
import { createHash } from 'node:crypto';
import { readFileSync, readdirSync } from 'node:fs';
import { spawnSync } from 'node:child_process';
import { join, relative, sep } from 'node:path';
import { fileURLToPath } from 'node:url';

export const inventorySchemaVersion = 1;
export const inventoryDate = '2026-11-09';
export const inventoryFiles = Object.freeze({ json: '2026-11-09-qualification-inventory.json', markdown: '2026-11-09-qualification-inventory.md' });
export const stockBaselineFile = '2026-11-09-stock-baseline.json';

const scriptsDir = fileURLToPath(new URL('.', import.meta.url));
export const defaultQaRoot = fileURLToPath(new URL('../../docs/qa/terminfo/', import.meta.url));

export const verdicts = Object.freeze(['supported', 'unsupported', 'inconclusive']);
/** Every layer an owned suite can measure; a claim naming anything else is refused. */
export const measuredLayerNames = Object.freeze(['stored-state', 'actual-scrollback', 'app-resolved-color', 'parent-derived-resolution', 'cursor-position-report', 'timed-default-output-audio', 'native-window-presentation', 'controlled-pixels', 'generated-input-child-bytes', 'pane-metadata-and-session-status', 'desktop-backend-reset-api', 'app-and-kernel-pty-geometry', 'parent-monotonic-timing']);
/** Suites whose ids are terminfo.dev benchmark ids; the two findings are Ntilde-specific and never counted as benchmark ids. */
const sgrAttrsFile = '2026-11-08-sgr-attributes-qualification.json';

const single = (suite, file, field) => ({ layout: 'single', file, field, doc: file.replace(/\.json$/, '.md'), suite });
const directory = (suite, dir, doc) => ({ layout: 'directory', dir, doc, suite });
/** The merged benchmark suites, in merge order. `exports` names the live contract module's suite id, version and case ids. */
export const benchmarkSuites = Object.freeze([
    { ...single('ascii-sgr', '2026-11-05-ascii-sgr-qualification.json', 'gradingReport'), module: 'ascii-sgr-contracts.mjs', exports: ['asciiSgrSuiteId', 'asciiSgrContractsVersion', 'asciiSgrCaseIds'], test: 'ascii-sgr-publication.test.mjs' },
    { ...single('sgr-colors', '2026-11-06-sgr-colors-qualification.json', 'sgrColorsReport'), module: 'sgr-colors-contracts.mjs', exports: ['sgrColorsSuiteId', 'sgrColorsContractsVersion', 'sgrColorsCaseIds'], test: 'sgr-colors-publication.test.mjs' },
    { ...single('sgr-rgb', '2026-11-07-sgr-rgb-qualification.json', 'sgrRgbReport'), module: 'sgr-rgb-contracts.mjs', exports: ['sgrRgbSuiteId', 'sgrRgbContractsVersion', 'sgrRgbCaseIds'], test: 'sgr-rgb-publication.test.mjs' },
    { ...single('sgr-attrs', sgrAttrsFile, 'sgrAttrsReport'), module: 'sgr-attrs-contracts.mjs', exports: ['sgrAttrsSuiteId', 'sgrAttrsContractsVersion', 'sgrAttrsCaseIds'], test: 'sgr-attrs-publication.test.mjs' },
    { ...directory('sgr-palette', '2026-11-08-sgr-palette', '2026-11-08-sgr-palette-qualification.md'), module: 'sgr-palette-contracts.mjs', exports: ['sgrPaletteSuiteId', 'sgrPaletteContractsVersion', 'sgrPaletteCaseIds'], test: 'sgr-palette-publication.test.mjs' },
    { ...directory('sgr-truecolor', '2026-11-08-sgr-truecolor', '2026-11-08-sgr-truecolor-qualification.md'), module: 'sgr-truecolor-contracts.mjs', exports: ['sgrTruecolorSuiteId', 'sgrTruecolorContractsVersion', 'sgrTruecolorCaseIds'], test: 'sgr-truecolor-publication.test.mjs' },
    { ...directory('sgr-underline', '2026-11-08-sgr-underline', '2026-11-08-sgr-underline-qualification.md'), module: 'sgr-underline-contracts.mjs', exports: ['sgrUnderlineSuiteId', 'sgrUnderlineContractsVersion', 'sgrUnderlineCaseIds'], test: 'sgr-underline-publication.test.mjs' },
    { ...directory('sgr-underline-color', '2026-11-08-sgr-underline-color', '2026-11-08-sgr-underline-color-qualification.md'), module: 'sgr-underline-color-contracts.mjs', exports: ['sgrUnderlineColorSuiteId', 'sgrUnderlineColorContractsVersion', 'sgrUnderlineColorCaseIds'], test: 'sgr-underline-color-publication.test.mjs' },
    { ...directory('sgr-reset', '2026-11-08-sgr-selective-reset', '2026-11-08-sgr-selective-reset-qualification.md'), module: 'sgr-reset-contracts.mjs', exports: ['sgrResetSuiteId', 'sgrResetContractsVersion', 'sgrResetCaseIds'], test: 'sgr-reset-publication.test.mjs' },
    { ...directory('sgr-closure', '2026-11-08-sgr-closure', '2026-11-08-sgr-closure-qualification.md'), module: 'sgr-closure-contracts.mjs', exports: ['sgrClosureSuiteId', 'sgrClosureContractsVersion', 'sgrClosureCaseIds'], test: 'sgr-closure-publication.test.mjs' },
    { ...directory('erase-line', '2026-11-08-erase-line', '2026-11-08-erase-line-qualification.md'), module: 'erase-line-contracts.mjs', exports: ['eraseLineSuiteId', 'eraseLineContractsVersion', 'eraseLineCaseIds'], test: 'erase-line-publication.test.mjs' },
    { ...directory('erase-display', '2026-11-09-erase-display', '2026-11-09-erase-display-qualification.md'), module: 'erase-display-contracts.mjs', exports: ['eraseDisplaySuiteId', 'eraseDisplayContractsVersion', 'eraseDisplayCaseIds'], test: 'erase-display-publication.test.mjs' },
    { ...directory('char-edit', '2026-11-09-char-edit', '2026-11-09-char-edit-qualification.md'), module: 'char-edit-contracts.mjs', exports: ['charEditSuiteId', 'charEditContractsVersion', 'charEditCaseIds'], test: 'char-edit-publication.test.mjs' },
    { ...directory('line-edit', '2026-11-09-line-editing', '2026-11-09-line-editing-qualification.md'), module: 'line-edit-contracts.mjs', exports: ['lineEditSuiteId', 'lineEditContractsVersion', 'lineEditCaseIds'], test: 'line-edit-publication.test.mjs' },
    { ...directory('charsets', '2026-11-09-charsets', '2026-11-09-charsets-qualification.md'), module: 'charsets-contracts.mjs', exports: ['charsetsSuiteId', 'charsetsContractsVersion', 'charsetsCaseIds'], test: 'charsets-publication.test.mjs' },
    { ...directory('scrollback', '2026-11-09-scrollback', '2026-11-09-scrollback-qualification.md'), module: 'scrollback-contracts.mjs', exports: ['scrollbackSuiteId', 'scrollbackContractsVersion', 'scrollbackCaseIds'], test: 'scrollback-publication.test.mjs' },
    { ...directory('saved-reset', '2026-11-09-saved-reset', '2026-11-09-saved-reset-qualification.md'), module: 'saved-reset-contracts.mjs', exports: ['savedResetSuiteId', 'savedResetContractsVersion', 'savedResetCaseIds'], test: 'saved-reset-publication.test.mjs' },
    { ...directory('erase-attrs-region', '2026-11-09-erase-attrs-region', '2026-11-09-erase-attrs-region-qualification.md'), module: 'erase-attrs-region-contracts.mjs', exports: ['eraseAttrsRegionSuiteId', 'eraseAttrsRegionContractsVersion', 'eraseAttrsRegionCaseIds'], test: 'erase-attrs-region-publication.test.mjs' },
    { ...directory('attr-rect', '2026-11-09-attr-rect', '2026-11-09-attr-rect-qualification.md'), module: 'attr-rect-contracts.mjs', exports: ['attrRectSuiteId', 'attrRectContractsVersion', 'attrRectCaseIds'], test: 'attr-rect-publication.test.mjs' },
    { ...directory('cursor', '2026-11-09-cursor', '2026-11-09-cursor-qualification.md'), module: 'cursor-qual-contracts.mjs', exports: ['cursorQualSuiteId', 'cursorQualContractsVersion', 'cursorQualCaseIds'], test: 'cursor-qual-publication.test.mjs' },
    { ...directory('erase-chars-history', '2026-11-09-erase-chars-history', '2026-11-09-erase-chars-history-qualification.md'), module: 'erase-chars-history-contracts.mjs', exports: ['eraseCharsHistorySuiteId', 'eraseCharsHistoryContractsVersion', 'eraseCharsHistoryCaseIds'], test: 'erase-chars-history-publication.test.mjs' },
    { ...directory('selective-erase', '2026-11-09-selective-erase', '2026-11-09-selective-erase-qualification.md'), module: 'selective-erase-contracts.mjs', exports: ['selectiveEraseSuiteId', 'selectiveEraseContractsVersion', 'selectiveEraseCaseIds'], test: 'selective-erase-publication.test.mjs' },
    { ...directory('rect-edit', '2026-11-09-rectangle-editing', '2026-11-09-rectangle-editing-qualification.md'), module: 'rect-edit-contracts.mjs', exports: ['rectEditSuiteId', 'rectEditContractsVersion', 'rectEditCaseIds'], test: 'rect-edit-publication.test.mjs' },
    { ...directory('col-edit', '2026-11-10-column-editing', '2026-11-10-column-editing-qualification.md'), module: 'col-edit-contracts.mjs', exports: ['colEditSuiteId', 'colEditContractsVersion', 'colEditCaseIds'], test: 'col-edit-publication.test.mjs' },
    { ...directory('rect-checksum', '2026-11-10-rectangle-checksum', '2026-11-10-rectangle-checksum-qualification.md'), module: 'rect-checksum-contracts.mjs', exports: ['rectChecksumSuiteId', 'rectChecksumContractsVersion', 'rectChecksumCaseIds'], test: 'rect-checksum-publication.test.mjs' },
    { ...directory('lr-margins', '2026-11-10-left-right-margins', '2026-11-10-left-right-margins-qualification.md'), module: 'lr-margins-contracts.mjs', exports: ['lrMarginsSuiteId', 'lrMarginsContractsVersion', 'lrMarginsCaseIds'], test: 'lr-margins-publication.test.mjs' },
    { ...directory('routed-input', '2026-11-11-routed-input', '2026-11-11-routed-input-qualification.md'), module: 'routed-input-contracts.mjs', exports: ['routedInputGradedSuiteId', 'routedInputContractsVersion', 'routedInputCaseIds'], test: 'routed-input-publication.test.mjs' },
    { ...directory('color-reset', '2026-11-11-runtime-color-reset', '2026-11-11-runtime-color-reset-qualification.md'), module: 'color-reset-contracts.mjs', exports: ['colorResetSuiteId', 'colorResetContractsVersion', 'colorResetCaseIds'], test: 'color-reset-publication.test.mjs' },
    { ...directory('osc133', '2026-11-11-osc133', '2026-11-11-osc133-qualification.md'), module: 'osc133-contracts.mjs', exports: ['osc133SuiteId', 'osc133ContractsVersion', 'osc133CaseIds'], test: 'osc133-publication.test.mjs' },
    { ...directory('osc78', '2026-11-11-osc7-osc8', '2026-11-11-osc7-osc8-qualification.md'), module: 'osc78-contracts.mjs', exports: ['osc78SuiteId', 'osc78ContractsVersion', 'osc78CaseIds'], test: 'osc78-publication.test.mjs' },
    { ...directory('title-stack', '2026-11-11-title-stack', '2026-11-11-title-stack-qualification.md'), module: 'title-stack-contracts.mjs', exports: ['titleStackSuiteId', 'titleStackContractsVersion', 'titleStackCaseIds'], test: 'title-stack-publication.test.mjs' },
    { ...directory('osc-title', '2026-11-12-osc-title', '2026-11-12-osc-title-qualification.md'), module: 'osc-title-contracts.mjs', exports: ['oscTitleSuiteId', 'oscTitleContractsVersion', 'oscTitleCaseIds'], test: 'osc-title-publication.test.mjs' },
    { ...directory('insert-replace', '2026-11-12-insert-replace', '2026-11-12-insert-replace-qualification.md'), module: 'insert-replace-contracts.mjs', exports: ['insertReplaceSuiteId', 'insertReplaceContractsVersion', 'insertReplaceCaseIds'], test: 'insert-replace-publication.test.mjs' },
    { ...directory('xtgettcap', '2026-11-12-xtgettcap', '2026-11-12-xtgettcap-qualification.md'), module: 'xtgettcap-contracts.mjs', exports: ['xtgettcapSuiteId', 'xtgettcapContractsVersion', 'xtgettcapCaseIds'], test: 'xtgettcap-publication.test.mjs' },
    { ...directory('modify-other-keys', '2026-11-12-modify-other-keys', '2026-11-12-modify-other-keys-qualification.md'), module: 'modify-other-keys-contracts.mjs', exports: ['modifyOtherKeysGradedSuiteId', 'modifyOtherKeysContractsVersion', 'modifyOtherKeysCaseIds'], test: 'modify-other-keys-publication.test.mjs' },
    { ...directory('osc9', '2026-11-13-osc9', '2026-11-13-osc9-qualification.md'), module: 'osc9-contracts.mjs', exports: ['osc9SuiteId', 'osc9ContractsVersion', 'osc9CaseIds'], test: 'osc9-publication.test.mjs' },
    // The current fixed-App reflow retest; the historical unsupported publication remains frozen below.
    { ...directory('ascii-reflow', '2026-11-16-ascii-reflow-fix', '2026-11-16-ascii-reflow-fix-qualification.md'), module: 'ascii-reflow-contracts.mjs', exports: ['asciiReflowSuiteId', 'asciiReflowContractsVersion', 'asciiReflowCaseIds'], test: 'ascii-reflow-fix-publication.test.mjs' },
    { ...directory('notify', '2026-11-14-notify', '2026-11-14-notify-qualification.md'), module: 'notify-contracts.mjs', exports: ['notifySuiteId', 'notifyContractsVersion', 'notifyCaseIds'], test: 'notify-publication.test.mjs' },
    { ...directory('selection-colors', '2026-11-12-selection-colors', '2026-11-12-selection-colors-qualification.md'), module: 'selection-colors-contracts.mjs', exports: ['selectionColorsSuiteId', 'selectionColorsContractsVersion', 'selectionColorsCaseIds'], test: 'selection-colors-publication.test.mjs' },
    { ...directory('devq', '2026-11-15-device-queries', '2026-11-15-device-queries-qualification.md'), module: 'devq-contracts.mjs', exports: ['devqSuiteId', 'devqContractsVersion', 'devqCaseIds'], test: 'devq-publication.test.mjs' },
    { ...directory('xcs', '2026-11-15-xterm-color-stack', '2026-11-15-xterm-color-stack-qualification.md'), module: 'xcs-contracts.mjs', exports: ['xcsSuiteId', 'xcsContractsVersion', 'xcsCaseIds'], test: 'xcs-publication.test.mjs' },
    { ...directory('xss', '2026-11-15-xterm-sgr-stack', '2026-11-15-xterm-sgr-stack-qualification.md'), module: 'xss-contracts.mjs', exports: ['xssSuiteId', 'xssContractsVersion', 'xssCaseIds'], test: 'xss-publication.test.mjs' },
    { ...directory('mex', '2026-11-15-mouse-extended', '2026-11-15-mouse-extended-qualification.md'), module: 'mex-contracts.mjs', exports: ['mexGradedSuiteId', 'mexContractsVersion', 'mexCaseIds'], test: 'mex-publication.test.mjs' },
    // Core-to-inventory reconciliation: two ids whose Core requirement rows pass; restated from the Core-gaps suite retained in the newest merged run.
    { ...directory('core-gaps', '2026-11-15-core-gaps', '2026-11-15-core-gaps-qualification.md'), module: 'core-gaps-contracts.mjs', exports: ['coreGapsQualSuiteId', 'coreGapsQualContractsVersion', 'coreGapsQualCaseIds'], test: 'core-gaps-publication.test.mjs' },
    { ...directory('xsv', '2026-11-16-xterm-saved-modes', '2026-11-16-xterm-saved-modes-qualification.md'), module: 'xsv-contracts.mjs', exports: ['xsvSuiteId', 'xsvContractsVersion', 'xsvCaseIds'], test: 'xsv-publication.test.mjs' },
    { ...directory('kcl', '2026-11-15-kitty-color-control', '2026-11-15-kitty-color-control-qualification.md'), module: 'kcl-contracts.mjs', exports: ['kclSuiteId', 'kclContractsVersion', 'kclCaseIds'], test: 'kcl-publication.test.mjs' },
    { ...directory('pxm', '2026-11-16-sgr-pixel-mouse', '2026-11-16-sgr-pixel-mouse-qualification.md'), module: 'pxm-contracts.mjs', exports: ['pxmGradedSuiteId', 'pxmContractsVersion', 'pxmCaseIds'], test: 'pxm-publication.test.mjs' },
    // Retrospective replay over the already-receipted SGR-truecolor foreground fixture.
    { ...directory('extensions-truecolor', '2026-11-16-extensions-truecolor', '2026-11-16-extensions-truecolor-qualification.md'), module: 'extensions-truecolor-publication.mjs', exports: ['extensionTruecolorSuiteId', 'extensionTruecolorVersion', 'extensionTruecolorIds'], receiptSuiteId: 'ntilde-owned-sgr-truecolor-graded-v1', test: 'extensions-truecolor-publication.test.mjs' },
    // The current OSC 633 remeasurement on the implementing App; the historical unsupported publication remains frozen below.
    { ...directory('osc633', '2026-11-16-osc633-implementation', '2026-11-16-osc633-implementation-qualification.md'), module: 'osc633-inventory.mjs', exports: ['osc633SuiteId', 'osc633ContractsVersion', 'osc633CaseIds'], test: 'osc633-implementation-publication.test.mjs' },
    { ...directory('modify-other-keys-3', '2026-11-27-modify-other-keys-3', '2026-11-27-modify-other-keys-3/report.md'), module: 'modify-other-keys-3-publication.mjs', exports: ['suiteId', 'contractsVersion', 'caseIds'], test: 'modify-other-keys-3-publication.test.mjs' },
    { ...directory('osc633-metadata', '2026-11-26-osc633-metadata', '2026-11-26-osc633-metadata/report.md'), module: 'osc633-metadata-contracts.mjs', exports: ['suiteId', 'contractsVersion', 'caseIds'], test: 'osc633-metadata-publication.test.mjs' },
    // Static SIXEL and iTerm2 pixels: pinned callbacks replayed, effect contracts composed from the owned static-image carrier suite of the same run.
    { ...directory('static-images', '2026-11-16-static-images', '2026-11-16-static-images-qualification.md'), module: 'static-images-qualification.mjs', exports: ['staticImagesQualificationSuiteId', 'staticImagesQualificationVersion', 'staticImagesQualificationIds'], receiptSuiteId: 'ntilde-owned-static-images-v1', test: 'static-images-publication.test.mjs' },
    { ...directory('sixel-native-fidelity', '2026-11-26-sixel-native-fidelity', '2026-11-26-sixel-native-fidelity/report.md'), module: 'sixel-native-publication.mjs', exports: ['sixelNativeSuiteId', 'sixelNativeVersion', 'sixelNativeIds'], receiptSuiteId: 'ntilde-owned-static-images-v1', test: 'sixel-native-publication.test.mjs' },
    // Issue #984: the first aggregate qualification. Both pinned aggregate probes read only the declared semanticPrompts
    // capability and perform no readback; this projection replays them over two admitted, separately receipted marker
    // publications and binds the primary (OSC 633) carrier receipt at the suite level, the OSC 133 carrier per case.
    // `carrierSuites` makes its claims transitive: a carrier whose own rederivation fails lends no verdict to them.
    { ...directory('shell-integration-aggregates', '2026-11-16-shell-integration-aggregates', '2026-11-16-shell-integration-aggregates-qualification.md'), module: 'shell-integration-aggregates-contracts.mjs', exports: ['aggregatesSuiteId', 'aggregatesVersion', 'aggregateCaseIds'], carrierSuites: ['osc133', 'osc633'], receiptSuiteId: 'ntilde-owned-osc633-graded-v1', test: 'shell-integration-aggregates-publication.test.mjs' },
    { ...directory('osc633-vscode-reassessment', '2026-11-26-osc633-aggregate-reassessment', '2026-11-26-osc633-aggregate-reassessment/report.md'),
        module: 'osc633-aggregate-reassessment.mjs', exports: ['suiteId', 'contractsVersion', 'caseIds'],
        carrierSuites: ['osc633', 'osc633-metadata'], supersedesInconclusive: 'shell-integration-aggregates', test: 'osc633-aggregate-reassessment-publication.test.mjs' },
    // OSC 5/105 qualification on the integrated App: the registered run uses receipt schema 72 and source policy v65; earlier publications remain retained.
    { ...directory('osc5', '2026-11-17-osc5-special-colors-integrated', '2026-11-17-osc5-special-colors-qualification.md'), module: 'osc5-inventory.mjs', exports: ['osc5SuiteId', 'osc5ContractsVersion', 'osc5CaseIds'], test: 'osc5-publication.test.mjs' },
    // rxvt OSC 720 (view up / erase saved lines): pinned terminal path preserved inconclusive by design, the replayed termless function and one effect contract, graded from the App view position, history, cursor and screen with wheel and ED 3 controls.
    { ...directory('osc720', '2026-11-17-osc720', '2026-11-17-osc720-qualification.md'), module: 'osc720-inventory.mjs', exports: ['osc720SuiteId', 'osc720ContractsVersion', 'osc720CaseIds'], test: 'osc720-publication.test.mjs' },
    { ...directory('osc22', '2026-11-17-osc22', '2026-11-17-osc22-qualification.md'), module: 'osc22-inventory.mjs', exports: ['osc22SuiteId', 'osc22ContractsVersion', 'osc22CaseIds'], test: 'osc22-publication.test.mjs' },
    { ...directory('font-size', '2026-11-18-osc-font-queries', '2026-11-18-osc-font-queries-qualification.md'), module: 'font-size-contracts.mjs', exports: ['fontSizeSuiteId', 'fontSizeVersion', 'fontSizeIds'], test: 'font-size-publication.test.mjs' },
    // Kitty graphics animation: the pinned callbacks replayed (always inconclusive), one effect contract composed from the owned animation carrier of the same run.
    { ...directory('kitty-animation', '2026-11-16-kitty-animation', '2026-11-16-kitty-animation-qualification.md'), module: 'kitty-animation-qualification.mjs', exports: ['kittyAnimationQualificationSuiteId', 'kittyAnimationQualificationVersion', 'kittyAnimationQualificationIds'], receiptSuiteId: 'ntilde-owned-kitty-animation-v2', test: 'kitty-animation-publication.test.mjs' },
    // Kitty Unicode placeholders (#989): the pinned callbacks replayed (always inconclusive), one effect contract per kind of tab composed from the owned placeholder carrier. The ordinary-tab publication is the registered claim;
    // the persistent-tab publication is rederived by the same test and measures the same id in the other kind of tab.
    { ...directory('kitty-placeholders', '2026-11-19-kitty-placeholders-direct', '2026-11-19-kitty-placeholders-qualification.md'), module: 'kitty-placeholders-qualification.mjs', exports: ['directPlaceholdersQualificationSuiteId', 'placeholdersQualificationVersion', 'kittyPlaceholdersQualificationIds'], receiptSuiteId: 'ntilde-owned-kitty-placeholders-direct-receipt-v1', test: 'kitty-placeholders-publication.test.mjs' },
    { ...directory('cell-size', '2026-11-17-osc-cell-size-integrated', '2026-11-17-osc-cell-size-integrated-qualification.md'), module: 'cell-size-contracts.mjs', exports: ['cellSizeSuiteId', 'cellSizeVersion', 'cellSizeIds'], test: 'cell-size-integrated-publication.test.mjs' },
    // OSC 3008 hierarchical contexts (#997): the pinned probe is inconclusive by construction; the effect contract is a recorded divergence.
    { ...directory('osc3008', '2026-11-17-osc3008', '2026-11-17-osc3008-qualification.md'), module: 'osc3008-inventory.mjs', exports: ['osc3008SuiteId', 'osc3008ContractsVersion', 'osc3008CaseIds'], test: 'osc3008-publication.test.mjs' },
    // iTerm2 feature reporting (#995): the pinned query accepts any feature string and the effect contract demands the specification-framed declaration; pinned, effect and stock are all supported.
    { ...directory('caps', '2026-11-17-osc1337-capabilities', '2026-11-17-osc1337-capabilities-qualification.md'), module: 'caps-inventory.mjs', exports: ['capsSuiteId', 'capsContractsVersion', 'capsCaseIds'], test: 'caps-publication.test.mjs' },
    // xterm pointer colors (#991): the pinned termless probe needs a complete rgb reply and the terminal probe is inconclusive by construction; the effect contract grades every OSC 13/14/113/114 spelling ignored, a recorded divergence.
    { ...directory('pcl', '2026-11-20-pointer-color', '2026-11-20-pointer-color-qualification.md'), module: 'pcl-inventory.mjs', exports: ['pclSuiteId', 'pclContractsVersion', 'pclCaseIds'], test: 'pcl-publication.test.mjs' },
    // DECCOLM (#1000): the pinned termless probe is inconclusive by construction and the terminal probe is inconclusive while mode 3 is not recognized; the effect contract grades mode 3 and mode 40 ignored on both the App and the kernel PTY grid, a recorded divergence.
    { ...directory('dcl', '2026-11-23-deccolm', '2026-11-23-deccolm-qualification.md'), module: 'dcl-inventory.mjs', exports: ['dclSuiteId', 'dclContractsVersion', 'dclCaseIds'], test: 'dcl-publication.test.mjs' },
    { ...directory('deccolm-switching', '2026-11-29-deccolm-switching', '2026-11-29-deccolm-switching/report.md'),
        module: 'legacy-comparison/column-switch-publication.mjs', exports: ['suiteId', 'contractsVersion', 'caseIds'],
        supersedesUnsupported: 'dcl', test: 'column-switch-publication.test.mjs' },
    { ...directory('osc720-support', '2026-12-01-osc720-support', '2026-12-01-osc720-support/report.md'),
        module: 'osc720-support-publication.mjs', exports: ['suiteId', 'contractsVersion', 'caseIds'],
        supersedesUnsupported: 'osc720', test: 'osc720-support-publication.test.mjs' },
    // DECSCLM (#1001): the pinned termless probe is inconclusive by construction and the terminal probe is inconclusive while mode 4 is not recognized; the effect contract grades mode 4 ignored (a forty-line scroll burst identical and inside a timing bound that smooth scrolling could not meet), a recorded divergence.
    { ...directory('dsl', '2026-11-25-decsclm', '2026-11-25-decsclm-qualification.md'), module: 'dsl-inventory.mjs', exports: ['dslSuiteId', 'dslContractsVersion', 'dslCaseIds'], test: 'dsl-publication.test.mjs' },
    { ...directory('osc5522-clipboard', '2026-11-27-osc5522-clipboard', '2026-11-27-osc5522-clipboard/report.md'),
        module: 'osc5522-clipboard-results.mjs', exports: ['suiteId', 'contractsVersion', 'caseIds'],
        stockUnsupportedCase: 'extensions.osc5522-clipboard', test: 'osc5522-clipboard-publication.test.mjs' },
    { ...directory('prompt-parts', '2026-11-27-contour-prompt-parts', '2026-11-27-contour-prompt-parts/report.md'),
        module: 'prompt-parts-contracts.mjs', exports: ['suiteId', 'contractsVersion', 'caseIds'], test: 'prompt-parts-publication.test.mjs' },
    { ...directory('osc52-read', '2026-11-27-osc52-read', '2026-11-27-osc52-read/report.md'),
        module: 'osc52-read-results.mjs', exports: ['suiteId', 'contractsVersion', 'caseIds'], test: 'osc52-read-publication.test.mjs' },
    { ...directory('osc440', '2026-11-29-osc440-audio', '2026-11-29-osc440-audio/report.md'),
        module: 'osc-audio-contract.mjs', exports: ['suiteId', 'contractsVersion', 'caseIds'], test: 'osc-audio-publication.test.mjs' },
    { ...directory('osc555', '2026-11-27-osc555-flash', '2026-11-27-osc555-flash/report.md'),
        module: 'osc-flash-contract.mjs', exports: ['suiteId', 'contractsVersion', 'caseIds'], test: 'osc-flash-publication.test.mjs' },
    { ...directory('osc701-locale', '2026-11-29-osc701-locale', '2026-11-29-osc701-locale/report.md'),
        module: 'osc701-publication.mjs', exports: ['suiteId', 'contractsVersion', 'caseIds'], test: 'osc701-publication.test.mjs' },
    { ...directory('osc702-version', '2026-11-29-osc702-version', '2026-11-29-osc702-version/report.md'),
        module: 'osc702-publication.mjs', exports: ['suiteId', 'contractsVersion', 'caseIds'], test: 'osc702-publication.test.mjs' },
    { ...directory('osc710-font-normal', '2026-11-29-osc710-font-normal', '2026-11-29-osc710-font-normal/report.md'),
        module: 'osc710-publication.mjs', exports: ['suiteId', 'contractsVersion', 'caseIds'], test: 'osc710-publication.test.mjs' },
    { ...directory('decsscls', '2026-11-29-decsscls', '2026-11-29-decsscls/report.md'),
        module: 'decsscls-contract.mjs', exports: ['suiteId', 'contractsVersion', 'caseIds'],
        unregisteredCase: 'modes.decsscls', test: 'decsscls-publication.test.mjs' },
]);

/**
 * Publication tests that are deliberately not benchmark-suite registrations. Every `*-publication*.test.mjs` under scripts/terminfo must be
 * a registered suite or finding (above) or appear here with its reason, so a newly merged graded publication cannot be silently left out of
 * the inventory: the registry is explicit, and `qualification-inventory.test.mjs` refuses an unclassified test.
 */
export const nonInventoryPublicationTests = Object.freeze({
    'rich-identity-publication.test.mjs': 'standalone Rich TUI applicability and observer-gap assessment for OSC 176 and OSC 666',
    'font-ligatures-publication.test.mjs': 'standalone Rich TUI render qualification for an unprobed case',
    'emoji-presentation-publication.test.mjs': 'standalone flag and presentation pixels for two already qualified Unicode width cases',
    'unicode-width-rendering-publication.test.mjs': 'standalone wide-wrap and ambiguous-width pixels for two already qualified Unicode IDs',
    'unicode-rendering-publication.test.mjs': 'standalone rendered pixels for two already qualified Unicode width cases',
    'kitty-color-stack-publication.test.mjs': 'standalone owned Kitty foreground round trip and nested palette restoration for two stock-supported cases',
    'device-state-publication.test.mjs': 'standalone owned DECRQSS SGR and DSR 996 state checks for two stock-supported cases',
    'device-identity-publication.test.mjs': 'standalone owned DA3 and XTVERSION replies for two stock-supported cases',
    'xtwinops-pixels-publication.test.mjs': 'standalone owned text-area and cell pixel reports for two stock-supported cases',
    'sixel-reports-publication.test.mjs': 'standalone owned DA1 and Sixel geometry replies for two stock-supported cases',
    'osc66-publication.test.mjs': 'standalone owned OSC 66 cursor and rendered ink evidence for a stock-supported case',
    'kitty-aggregate-publication.test.mjs': 'standalone Rich TUI Kitty negotiation and graphics query assessments for two stock-supported cases',
    'kitty-graphics-publication.test.mjs': 'standalone owned Kitty transmit and display pixels for two cases already supported by the stock baseline',
    'rich-x11-kitty-keyboard-publication.test.mjs': 'standalone owned Rich TUI keyboard effects for five stock-supported negotiation cases',
    'rich-term-features-publication.test.mjs': 'standalone direct-local TERM_FEATURES inheritance and capability-reply assessment',
    'rich-vendor-environment-publication.test.mjs': 'standalone Rich TUI applicability assessment for four manual vendor cases without runnable pinned probes',
    'rich-x11-kitty-clicks-publication.test.mjs': 'standalone owned Rich TUI prompt click effect for a case without a runnable pinned probe',
    'unicode-boundary-publication.test.mjs': 'standalone owned Unicode assessment of three cases already supported by the stock baseline',
    'unicode-width-publication.test.mjs': 'standalone owned Unicode assessment of five cases already supported by the stock baseline',
    'cell-size-publication.test.mjs': 'frozen pre-integration source-policy v63 cell-size result; current integrated v64 remeasurement is the active suite claim',
    'osc633-publication.test.mjs': 'frozen historical unsupported OSC 633 result; the current implementing-App remeasurement is the active suite claim',
    'ascii-reflow-publication.test.mjs': 'frozen historical unsupported reflow result; current fixed-App retest is the active suite claim',
    'modern-x11-keyboard-publication.test.mjs': 'one XTEST keyboard criterion within the frozen Modern assessment; adds no benchmark-suite claim',
    'modern-x11-clipboard-paste-publication.test.mjs': 'one X11 clipboard paste criterion within the frozen Modern assessment; adds no benchmark-suite claim',
    'modern-x11-keypad-publication.test.mjs': 'one XTEST keypad criterion within the frozen Modern assessment; adds no benchmark-suite claim',
    'modern-x11-osc52-clipboard-publication.test.mjs': 'one OSC 52 round-trip criterion within the frozen Modern assessment; adds no benchmark-suite claim',
    'modern-x11-osc52-write-publication.test.mjs': 'one OSC 52 write criterion within the frozen Modern assessment; adds no benchmark-suite claim',
    'modern-x11-focus-publication.test.mjs': 'one X11 focus-tracking criterion within the frozen Modern assessment; adds no benchmark-suite claim',
    'modern-x11-mouse-publication.test.mjs': 'three X11 App criteria within the frozen Modern assessment; adds no benchmark-suite claim',
    'modern-child-environment-publication.test.mjs': 'four manual environment criteria within the frozen Modern assessment; adds no benchmark-suite claim',
    'modern-osc7-cwd-publication.test.mjs': 'OSC 7 App tooltip criterion within the frozen Modern assessment; adds no benchmark-suite claim',
    'modern-osc-titles-publication.test.mjs': 'OSC 2 and OSC 0 App criteria within the frozen Modern assessment; adds no benchmark-suite claim',
    'modern-viewport-publication.test.mjs': 'manual App viewport criterion within the frozen Modern assessment; adds no benchmark-suite claim',
    'modern-blink-publication.test.mjs': 'live blink criterion within the frozen Modern assessment; adds no benchmark-suite claim',
    'modern-modes-publication.test.mjs': 'two protocol criteria within the frozen Modern assessment; no benchmark-suite claim is added',
    'modern-cursor-publication.test.mjs': 'four criteria within the frozen Modern assessment; the retained cursor run adds no benchmark-suite claim',
    'modern-publication.test.mjs': 'frozen Modern requirement reassessment; preserves separate stock and owned semantic results without adding benchmark-suite claims',
    'image-publication.test.mjs': 'frozen pre-inventory real-App dataset (not a graded benchmark-suite report)',
    'input-publication.test.mjs': 'frozen pre-inventory real-App dataset (not a graded benchmark-suite report)',
    'query-publication.test.mjs': 'frozen pre-inventory real-App dataset (not a graded benchmark-suite report)',
    'reset-publication.test.mjs': 'frozen pre-inventory real-App dataset (not a graded benchmark-suite report)',
    'insert-replace-publication-projection.test.mjs': 'unit test of the projection of the registered insert-replace suite',
    'kitty-animation-persistent-publication.test.mjs': 'second measurement of the already registered extensions.kitty-graphics.animation, in a live persistent tab by its own receipt (no stock run); it adds no benchmark-suite claim or id',
    'kitty-animation-compose-publication.test.mjs': 'fourth measurement of the already registered extensions.kitty-graphics.animation, a=c frame composition in a live persistent tab by its own receipt (no stock run); it adds no benchmark-suite claim or id',
    'kitty-placeholder-grid-publication.test.mjs': 'second measurement of the already registered extensions.kitty-graphics.unicode-placeholders, a 4 x 2 grid in an ordinary and a persistent tab by their own receipts (no stock run); it adds no benchmark-suite claim or id',
    'kitty-animation-restore-publication.test.mjs': 'third measurement of the already registered extensions.kitty-graphics.animation, after a killed-and-restarted App in a persistent tab by its own receipt (no stock run); it adds no benchmark-suite claim or id',
    'common-core-publication.test.mjs': 'common-harness comparison, a different evidence class from owned effect contracts',
    'core-erase-publication.test.mjs': 'frozen Core requirement results, a different evidence class from owned effect contracts',
    'core-reverse-wide-publication.test.mjs': 'frozen Core requirement results, a different evidence class from owned effect contracts',
    'core-sgr-raster-publication.test.mjs': 'frozen Core requirement results, a different evidence class from owned effect contracts',
    'core-tab-stops-publication.test.mjs': 'frozen Core requirement results, a different evidence class from owned effect contracts',
    'core-text-cursor-publication.test.mjs': 'frozen Core requirement results, a different evidence class from owned effect contracts',
    'core-wrap-publication.test.mjs': 'frozen Core requirement results, a different evidence class from owned effect contracts',
});

/** Ntilde-specific findings: separate evidence, separate claims, never part of the benchmark id totals. */
export const findingSuites = Object.freeze([
    { suite: 'truecolor-literal-finding', dir: '2026-11-08-truecolor-literal-finding', doc: '2026-11-08-truecolor-literal-finding.md', module: 'truecolor-literal-finding-contracts.mjs',
        exports: ['truecolorFindingSuiteId', 'truecolorFindingContractsVersion', 'truecolorFindingCaseIds'], test: 'truecolor-literal-finding-publication.test.mjs',
        measuredLayer: 'stored-state and parent-derived resolution (stored literal against the App-resolved value, before and after the VT fix)' },
    { suite: 'sgr-underline-color-resolved', dir: '2026-11-08-underline-color-resolved', doc: '2026-11-08-underline-color-resolved-qualification.md', module: 'sgr-underline-color-resolved-contracts.mjs',
        exports: ['underlineResolvedSuiteId', 'underlineResolvedContractsVersion', 'underlineResolvedCaseIds'], test: 'sgr-underline-color-resolved-publication.test.mjs',
        measuredLayer: 'app-observed resolution (the App-reported underline color, kept separate from the parent-derived expectation)' },
]);

const sha256 = bytes => createHash('sha256').update(bytes).digest('hex');
/** Retained evidence is LF in git; a Windows checkout may add CR. Hash and size the LF form so the inventory is checkout-independent. */
const lf = bytes => Buffer.from(bytes.toString('latin1').replaceAll('\r\n', '\n'), 'latin1');
export const readText = path => readFileSync(path, 'utf8').replaceAll('\r\n', '\n');
const readJson = path => JSON.parse(readFileSync(path));
const posix = path => path.split(sep).join('/');

/** Stable digest over every retained file of one publication: `<relative path> <sha256>` lines, sorted.
 * Gzip is binary; normalizing its CRLF byte pairs would conceal corruption. Historical
 * archive formats retain their existing digest convention for publication compatibility. */
export function evidenceDigest(root, suite) {
    const files = [];
    const walk = dir => {
        for (const entry of readdirSync(dir, { withFileTypes: true }).sort((a, b) => byText(a.name, b.name))) {
            const path = join(dir, entry.name);
            if (entry.isDirectory()) walk(path);
            else files.push(path);
        }
    };
    if (suite.layout === 'single') files.push(join(root, suite.file));
    else walk(join(root, suite.dir));
    const entries = files.map(path => {
        const contents = readFileSync(path);
        return { path, bytes: path.endsWith('.gz') ? contents : lf(contents) };
    });
    const lines = entries.map(({ path, bytes }) => `${posix(relative(root, path))} ${sha256(bytes)}`);
    return { files: entries.length, bytes: entries.reduce((total, entry) => total + entry.bytes.length, 0), sha256: sha256(lines.join('\n')) };
}

/** Load one publication into `{ summary, report }` (cases fully materialized) whatever its retained layout. */
export function loadPublication(root, suite) {
    if (suite.layout === 'single') {
        const publication = readJson(join(root, suite.file));
        return { summary: publication, report: publication[suite.field] };
    }
    const dir = join(root, suite.dir);
    const summary = readJson(join(dir, 'summary.json'));
    const names = readdirSync(dir);
    let header;
    if (names.includes('report.json')) header = readJson(join(dir, 'report.json'));
    else if (names.includes('report-common.json')) header = readJson(join(dir, 'report-common.json'));
    else header = readJson(join(dir, 'journal-common.json')).reportHeader;
    // The report header lists cases as full objects, as ids, or not at all (the case files then name them).
    let cases = header.cases;
    if (!Array.isArray(cases) || cases.some(item => typeof item === 'string')) {
        const ids = (Array.isArray(cases) ? cases : header.caseIds)
            ?? names.filter(name => /^(?:case|report)-.+\.json$/.test(name) && name !== 'report-common.json').map(name => name.replace(/^(?:case|report)-/, '').replace(/\.json$/, ''));
        cases = ids.map(id => readJson(join(dir, names.includes(`report-${id}.json`) ? `report-${id}.json` : `case-${id}.json`)));
    }
    return { summary, report: { ...header, cases } };
}

/** The pinned verdict of one case. A pinned probe that neither passed nor carries an observation is not interpretable. */
export function pinnedVerdictOf(item) {
    // A case that retains both probe paths side by side (the XTGETTCAP batch's { termless, terminal }) pins the termless verdict.
    const observed = item.pinned?.observation?.outcome ?? item.pinned?.termless?.observation?.outcome;
    if (observed !== undefined) {
        if (!verdicts.includes(observed)) throw new Error(`${item.caseId}: unknown pinned outcome ${observed}.`);
        return observed;
    }
    if (item.pinned?.pass === true) return 'supported';
    // A probe that reports no semantic observable is not tested: inconclusive, never a verdict.
    if (['no-semantic-observable', 'no-registration'].includes(item.pinned?.notTested?.reason)) return 'inconclusive';
    throw new Error(`${item.caseId}: the retained pinned result has neither an observation nor a pass.`);
}

/** The independent effect-contract verdict. */
export function effectVerdictOf(item) {
    const outcome = item.contractResult?.outcome;
    if (!verdicts.includes(outcome)) throw new Error(`${item.caseId}: no effect-contract verdict is retained.`);
    return outcome;
}

const geometryLayersOf = evidence => evidence.includes('pty-geometry')
    ? ['stored-state', 'app-and-kernel-pty-geometry'] : ['app-and-kernel-pty-geometry'];

/** The coarse measured layers, derived from the retained evidence tag and the report's own scope sentence. */
export function measuredLayersOf(evidence, scope) {
    const text = String(evidence ?? '');
    const layers = [];
    // An "unchanged-state" tag (the XTGETTCAP batch) is the same stored-cell observation: complete screens, attributes and modes.
    if (/stored|cells|unchanged-state/.test(text)) layers.push('stored-state');
    if (/scrollback/.test(text)) layers.push('actual-scrollback');
    // The evidence tag decides whether a resolution layer was measured; the scope sentence only says where it came from (and often
    // says what was NOT measured, e.g. "never theme-resolved RGB").
    if (/resolved/.test(text)) {
        layers.push(/derived parent-side|parent-derived/i.test(scope ?? '') ? 'parent-derived-resolution' : 'app-resolved-color');
    }
    // Retained CPR exchanges and controlled synthetic-phase captures are their own layers, never folded into stored state.
    if (/cpr/.test(text)) layers.push('cursor-position-report');
    if (/timed-audio-device-tap/.test(text)) layers.push('timed-default-output-audio');
    if (/native-window-presentation/.test(text)) layers.push('native-window-presentation');
    if (/controlled-pixels/.test(text)) layers.push('controlled-pixels');
    // Declared App events routed through the production input path, measured as the exact bytes an independent child reader received.
    if (/generated-input/.test(text)) layers.push('generated-input-child-bytes');
    // Paired complete stored cells, raw pane metadata (input window, command/output anchors, title, cwd) and the session status the App reports.
    if (/pane-metadata/.test(text)) layers.push('pane-metadata-and-session-status');
    // A case that exercises the desktop collector's own backend reset() API (an asynchronous call whose sequence is retained and graded), beside stored cells.
    if (/backend-reset-api/.test(text)) layers.push('desktop-backend-reset-api');
    // Complete stored terminal state beside both grid readers: the App's paired screen grid and the kernel PTY grid the parent read with the system stty.
    if (/pty-geometry|kernel-pty-grid/.test(text)) layers.push(...geometryLayersOf(text));
    // Complete stored terminal state beside the parent's own monotonic timing of each fenced exchange (an upper bound of what the terminal needed).
    if (/and-timing/.test(text)) layers.push('stored-state', 'parent-monotonic-timing');
    if (layers.length === 0) throw new Error(`Cannot classify the measured layer of evidence "${text}".`);
    return layers;
}

const divergenceOf = (item, pinned, effect) => {
    if (item.divergence) {
        return { recordedInReport: true, kind: item.divergence.kind, pinned: item.divergence.pinnedOutcome ?? pinned, effect: item.divergence.contractOutcome ?? effect,
            reason: item.pinned?.note ?? item.conclusion?.note ?? null };
    }
    if (pinned === effect) return null;
    return { recordedInReport: false, kind: 'derived-by-inventory:pinned-differs-from-effect', pinned, effect,
        reason: item.pinned?.observation?.note ?? item.pinned?.note ?? 'the pinned probe did not decide from the evidence this suite measured; a later suite re-measured the id at another layer' };
};

/** The receipt that binds the run, and the entry inside it that binds this suite's own observations. */
export function receiptBinding(receipt, suiteId) {
    if (!receipt) return null;
    const own = Object.values(receipt).find(value => value && typeof value === 'object' && value.suiteId === suiteId);
    const cell = receipt.suiteId === suiteId ? null : pick(receipt, ['file', 'sha256']);
    return { schemaVersion: receipt.schemaVersion, runId: receipt.runId ?? own?.runId ?? null, cellReceipt: cell,
        suiteEvidence: own ? pick(own, ['suiteId', 'file', 'sha256', 'runFile', 'runSha256', 'counts', 'contractsVersion']) : null };
}

const pick = (source, keys) => Object.fromEntries(keys.filter(key => source?.[key] !== undefined).map(key => [key, source[key]]));

/** The App/adapter/source identity of one measured run, with `null` where the retained summary does not record it. */
function runIdentity(summary, report) {
    const context = summary.context ?? {};
    const grading = report.adapter ?? summary.adapter ?? null;
    return {
        ownedRunId: summary.ownedRunId ?? summary.runId ?? null,
        measuredAt: summary.measuredAt ?? null,
        appRevision: summary.appRevision ?? summary.adapterRevision ?? (/\+([0-9a-f]{7,40})$/.exec(context.appVersion ?? '')?.[1] ?? null),
        appVersion: context.appVersion ?? null,
        appVersionSource: context.appVersionSource ?? null,
        executableSha256: context.executableSha256 ?? null,
        scriptsRevision: summary.scriptsRevision ?? null,
        collectorAdapterId: context.adapter ?? null,
        collectorAdapterBundleSha256: context.adapterBundleSha256 ?? null,
        gradingAdapterId: grading?.id ?? context.gradingAdapterId ?? null,
        gradingAdapterBundleSha256: grading?.bundleSha256 ?? null,
        sourceSnapshotPolicy: context.sourceSnapshotPolicy ?? null,
        sourceSnapshotManifestSha256: context.sourceSnapshotManifestSha256 ?? null,
    };
}

/** What the retained publication says about its stock-collector counts and whether they were measured in that run. */
export function stockProvenance(summary) {
    const stock = summary.stockCollector ?? null;
    if (!stock) return null;
    const runId = summary.stockCollectorRunId ?? null;
    let basis;
    if (stock.rerun === false) basis = 'carried-forward';
    else if (runId) basis = 'collected-run-id-recorded';
    else if (stock.rawSha256) basis = 'collected-raw-digest-recorded';
    else basis = 'unspecified';
    return { basis, runId, counts: stock.counts ?? null, suiteComplete: stock.suiteComplete ?? null, probeHash: stock.probeHash ?? null,
        rawSha256: stock.rawSha256 ?? null, sourceRevision: stock.sourceRevision ?? null, note: stock.note ?? null };
}

async function loadContract(suite) {
    const module = await import(new URL(suite.module, new URL('.', import.meta.url)));
    const [suiteId, version, caseIds] = suite.exports.map(name => {
        if (!(name in module)) throw new Error(`${suite.module} no longer exports ${name}.`);
        return module[name];
    });
    return { suiteId, contractsVersion: version, caseIds: [...caseIds] };
}

/** Run one suite's trusted rederivation: its publication test rebuilds the retained report from the retained journals. */
export function rederive(suite) {
    const test = join(scriptsDir, suite.test);
    // NODE_OPTIONS could filter or redirect the run; the reporter summary must also show tests that ran, passed and none that failed.
    const env = { ...process.env };
    delete env.NODE_OPTIONS;
    const run = spawnSync(process.execPath, ['--test', '--test-reporter=tap', test], { encoding: 'utf8', stdio: ['ignore', 'pipe', 'pipe'], maxBuffer: 1 << 26, env });
    const count = name => Number(new RegExp(String.raw`^# ${name} (\d+)$`, 'm').exec(run.stdout ?? '')?.[1] ?? Number.NaN);
    const ran = run.status === 0 && count('tests') > 0 && count('pass') === count('tests') && count('fail') === 0 && count('skipped') === 0;
    const result = { status: ran ? 'passed' : 'failed', command: `node --test scripts/terminfo/${suite.test}`, testSha256: testDigest(suite) };
    // Diagnostics for the CLI only: non-enumerable, so they are never serialized into the inventory.
    Object.defineProperty(result, 'output', { value: `${run.stdout ?? ''}${run.stderr ?? ''}${run.error ? String(run.error) : ''}` });
    return result;
}

/** The digest of the publication test that performs a suite's rederivation, so a result is bound to the test that produced it. */
export const testDigest = suite => sha256(lf(readFileSync(join(scriptsDir, suite.test))));

const rederivationOf = (suite, options) => {
    if (options.rederive === false) return { status: 'not-run', command: `node --test scripts/terminfo/${suite.test}`, testSha256: testDigest(suite) };
    return (options.rederivation ?? rederive)(suite);
};

async function suiteRecord(root, suite, options) {
    const { summary, report } = loadPublication(root, suite);
    const contract = await loadContract(suite);
    const ids = report.cases.map(item => item.caseId);
    return {
        reportCaseIds: ids,
        record: {
            suite: suite.suite,
            suiteId: report.suiteId ?? contract.suiteId,
            contractsVersion: report.contractsVersion ?? contract.contractsVersion,
            liveContractsVersion: contract.contractsVersion,
            publication: suite.layout === 'single' ? suite.file : `${suite.dir}/`,
            doc: suite.doc,
            ...(suite.carrierSuites ? { carrierSuites: suite.carrierSuites } : {}),
            caseCount: ids.length,
            caseIds: contract.caseIds,
            evidence: evidenceDigest(root, suite),
            receipt: receiptBinding(summary.receipt, suite.receiptSuiteId ?? report.suiteId ?? contract.suiteId),
            run: runIdentity(summary, report),
            stock: stockProvenance(summary),
            rederivation: rederivationOf(suite, options),
        },
        report,
        contract,
    };
}

/** Whether a suite may qualify claims: its own rederivation must have passed, and for an aggregate suite
 * every carrier the claim admits evidence from must have passed too — a failed carrier lends no verdict
 * to the claims that were built on top of it. */
export function rederivationAllows(status, carrierStatuses) {
    if (status !== 'passed') return false;
    return (carrierStatuses ?? []).every(entry => entry === 'passed');
}

/** The carriers one claim depends on: the carrier publication the case names, or all of the suite's
 * declared carriers when its report names none. A carrier id that no registered suite owns is refused
 * instead of being dropped — dropping it would leave the claim qualified without any carrier rederivation. */
export function resolveCarriers(suite, item, recordBySuite, statusBySuite) {
    if (!suite.carrierSuites?.length) return null;
    const carrierSuiteId = item.aggregateOf?.carrier ?? item.carrier?.suiteId ?? null;
    if (!carrierSuiteId) return { names: [...suite.carrierSuites], statuses: suite.carrierSuites.map(name => statusBySuite.get(name)) };
    const name = [...recordBySuite.values()].find(record => record.suiteId === carrierSuiteId)?.suite;
    if (!name || !statusBySuite.has(name)) {
        throw new Error(`${item.caseId}: aggregate names carrier suite id ${carrierSuiteId}, which no registered suite owns.`);
    }
    return { names: [name], statuses: [statusBySuite.get(name)] };
}

const claimOf = (suite, report, item, rederivationStatus, carriers = null) => {
    const pinned = pinnedVerdictOf(item), effect = effectVerdictOf(item);
    const allowed = rederivationAllows(rederivationStatus, carriers?.statuses);
    return {
        id: item.caseId,
        suite: suite.suite,
        status: allowed ? 'qualified' : 'declared-not-rederived',
        ...(carriers ? { carrierSuites: carriers.names } : {}),
        ...(suite.supersedesInconclusive ? { supersedesInconclusive: suite.supersedesInconclusive } : {}),
        ...(suite.supersedesUnsupported ? { supersedesUnsupported: suite.supersedesUnsupported } : {}),
        pinned: { verdict: pinned, note: item.pinned?.note ?? item.pinned?.observation?.note ?? null },
        effect: { verdict: effect },
        reportedConclusion: { outcome: item.conclusion?.outcome ?? null, grading: item.conclusion?.grading ?? null },
        divergence: divergenceOf(item, pinned, effect),
        measuredLayers: measuredLayersOf(item.conclusion?.evidence, report.scope),
        evidenceTag: item.conclusion?.evidence ?? null,
    };
};

const supersededSuite = claim => claim.supersedesInconclusive ?? claim.supersedesUnsupported;

const rollup = claims => {
    // Keep the original claim in force if its reassessment fails rederivation.
    const superseded = new Set(claims.filter(claim => claim.status === 'qualified').map(supersededSuite));
    const active = claims.filter(claim => !superseded.has(claim.suite) && (!supersededSuite(claim) || claim.status === 'qualified'));
    const effectVerdicts = [...new Set((active.length ? active : claims).map(claim => claim.effect.verdict))];
    return {
        pinned: { best: claims.some(claim => claim.pinned.verdict === 'supported') ? 'supported' : claims[0].pinned.verdict, byClaim: claims.map(claim => ({ suite: claim.suite, verdict: claim.pinned.verdict })) },
        effect: { verdict: effectVerdicts.length === 1 ? effectVerdicts[0] : 'mixed', byClaim: claims.map(claim => ({ suite: claim.suite, verdict: claim.effect.verdict })) },
    };
};

/** Aggregate counts, computed only from qualified claims; every consumer reads these instead of recounting. */
export function totalsOf(rows, baseline) {
    // Only qualified claims count, and a row's aggregate verdicts are re-derived from them alone: a failed suite must not lend its verdicts.
    const counted = rows.map(row => ({ row, claims: row.claims.filter(claim => claim.status === 'qualified') })).filter(entry => entry.claims.length > 0)
        .map(({ row, claims }) => ({ id: row.id, claims, ...rollup(claims) }));
    const qualified = counted;
    const effectSupported = qualified.filter(row => row.effect.verdict === 'supported');
    // A decided unsupported effect verdict is a measured result with retained evidence, never "not measured" and never promoted to supported.
    const effectUnsupported = qualified.filter(row => row.effect.verdict === 'unsupported');
    const pinnedSupported = qualified.filter(row => row.pinned.best === 'supported');
    const pinnedInconclusive = qualified.filter(row => row.pinned.best === 'inconclusive');
    const inconclusiveBaseline = Object.values(baseline.outcomes).filter(outcome => outcome === 'inconclusive').length;
    // The remaining counts are against the stock-inconclusive baseline: an id the stock collector never graded is neither in it nor remaining from it.
    const ofStockInconclusive = list => list.filter(row => baseline.outcomes[row.id] === 'inconclusive').length;
    const total = Object.keys(baseline.outcomes).length;
    const effectOtherCount = qualified.length - effectSupported.length - effectUnsupported.length;
    return {
        uniqueBenchmarkIds: qualified.length,
        suiteClaims: qualified.reduce((count, row) => count + row.claims.length, 0),
        idsWithMultipleClaims: qualified.filter(row => row.claims.length > 1).map(row => row.id),
        effectSupportedIds: effectSupported.length,
        effectUnsupportedIds: effectUnsupported.length,
        effectOtherIds: effectOtherCount,
        pinnedAndEffectSupportedIds: effectSupported.filter(row => row.pinned.best === 'supported').length,
        effectSupportedPinnedInconclusiveIds: pinnedInconclusive.filter(row => row.effect.verdict === 'supported').map(row => row.id),
        effectUnsupportedPinnedInconclusiveIds: pinnedInconclusive.filter(row => row.effect.verdict === 'unsupported').map(row => row.id),
        effectSupportedOfStockInconclusive: ofStockInconclusive(effectSupported),
        effectUnsupportedOfStockInconclusive: ofStockInconclusive(effectUnsupported),
        pinnedSupportedOfStockInconclusive: ofStockInconclusive(pinnedSupported),
        reassessedStockUnsupportedIds: qualified.filter(row => baseline.outcomes[row.id] === 'unsupported').map(row => row.id),
        ungradedStockIdsWithEvidence: qualified.filter(row => !(row.id in baseline.outcomes)).map(row => row.id),
        pinnedSupportedIds: pinnedSupported.length,
        baseline: {
            description: 'stock terminfo.dev@4.0.0 collector run, graded cases only',
            allCases: total,
            stockSupported: Object.values(baseline.outcomes).filter(outcome => outcome === 'supported').length,
            stockUnsupported: Object.values(baseline.outcomes).filter(outcome => outcome === 'unsupported').length,
            stockInconclusive: inconclusiveBaseline,
        },
        // `effectUnqualified` keeps its original meaning: stock-inconclusive ids without a supported effect verdict. It is the sum of three
        // distinct states: measured with an unsupported effect verdict, measured with another non-supported verdict, and not measured at all.
        remainingAgainstStockInconclusive: {
            effectUnqualified: inconclusiveBaseline - ofStockInconclusive(effectSupported),
            effectMeasuredUnsupported: ofStockInconclusive(effectUnsupported),
            effectMeasuredOther: ofStockInconclusive(qualified) - ofStockInconclusive(effectSupported) - ofStockInconclusive(effectUnsupported),
            effectNotMeasured: inconclusiveBaseline - ofStockInconclusive(qualified),
            notPinnedSupported: inconclusiveBaseline - ofStockInconclusive(pinnedSupported),
        },
    };
}

const isUnregistered = (id, claims) => claims.length > 0 && claims.every(claim =>
    benchmarkSuites.some(suite => suite.suite === claim.suite && suite.unregisteredCase === id));

/** Build the inventory. `options.rederive === false` skips the (slow) trusted rederivation and marks every claim unrederived. */
export async function buildInventory({ root = defaultQaRoot, ...options } = {}) {
    const baseline = readJson(join(root, stockBaselineFile));
    const suites = [], claimsById = new Map();
    const loaded = await Promise.all(benchmarkSuites.map(suite => suiteRecord(root, suite, options)));
    const statusBySuite = new Map(loaded.map(({ record }) => [record.suite, record.rederivation.status]));
    const recordBySuite = new Map(loaded.map(({ record }) => [record.suite, record]));
    // An aggregate case names the carrier publication it projects over; a claim depends on exactly that
    // carrier (all of the suite's carriers when its report names none). A failed carrier lends nothing.
    for (const [index, entry] of loaded.entries()) {
        const suite = benchmarkSuites[index];
        suites.push(entry.record);
        for (const item of entry.report.cases) {
            if (!claimsById.has(item.caseId)) claimsById.set(item.caseId, []);
            claimsById.get(item.caseId).push(claimOf(suite, entry.report, item, entry.record.rederivation.status, resolveCarriers(suite, item, recordBySuite, statusBySuite)));
        }
    }
    const benchmark = [...claimsById].sort(([a], [b]) => byText(a, b)).map(([id, claims]) => ({ id, kind: 'benchmark', stockOutcome: baseline.outcomes[id] ?? null,
        ...(Object.hasOwn(baseline.ungradedDiagnostics ?? {}, id) ? { stockStatus: 'ungraded-collector-error' } : {}),
        ...(isUnregistered(id, claims) ? { stockStatus: 'ungraded-unregistered' } : {}), ...rollup(claims), claims }));
    const findings = await Promise.all(findingSuites.map(suite => {
        const publication = suite.suite === 'truecolor-literal-finding' ? null : loadPublication(root, { layout: 'directory', dir: suite.dir });
        return findingRecord(root, suite, publication, options);
    }));
    const diagnostics = Object.entries(baseline.ungradedDiagnostics ?? {}).map(([id, diagnostic]) => ({
        id, graded: false, suiteComplete: baseline.source.suiteComplete, kind: diagnostic.kind, name: diagnostic.name, message: diagnostic.message,
        note: 'An ungraded collector diagnostic, retained as such. It is not an unsupported case: the stock unsupported count is separate.' }));
    const inventory = {
        schemaVersion: inventorySchemaVersion,
        generatedFor: inventoryDate,
        reproduce: ['node scripts/terminfo-inventory.mjs --write --rederive', 'node scripts/terminfo-inventory.mjs --check'],
        pinned: { package: baseline.source.pinnedPackage, bundleSha256: baseline.source.pinnedBundleSha256, probeHash: baseline.source.probeHash },
        stockBaseline: { file: stockBaselineFile, ...pick(baseline.source, ['stockCollectorRunId', 'measuredAt', 'identity', 'suiteComplete', 'rawSha256', 'freshness', 'localRawArtifact']), target: baseline.source.target, counts: baseline.counts, stockUnsupported: baseline.stockUnsupported },
        totals: totalsOf(benchmark, baseline),
        suites,
        benchmark,
        findings,
        ungradedDiagnostics: diagnostics,
    };
    assertInventory(inventory, { baseline, contracts: new Map(loaded.map(entry => [entry.record.suite, entry.contract])), reportCaseIds: new Map(loaded.map(entry => [entry.record.suite, entry.reportCaseIds])) });
    return inventory;
}

async function findingRecord(root, suite, publication, options) {
    const contract = await loadContract(suite);
    const dir = join(root, suite.dir);
    const summaryFile = readJson(join(dir, 'summary.json'));
    const rederivation = rederivationOf(suite, options);
    const base = { suite: suite.suite, kind: 'ntilde-finding', suiteId: contract.suiteId, contractsVersion: contract.contractsVersion, publication: `${suite.dir}/`, doc: suite.doc,
        caseIds: contract.caseIds, measuredLayer: suite.measuredLayer, evidence: evidenceDigest(root, { layout: 'directory', dir: suite.dir }), rederivation };
    if (suite.suite === 'truecolor-literal-finding') {
        return { ...base, run: { before: pick(summaryFile.before, ['runId', 'appRevision', 'scriptsRevision', 'sourceSnapshotPolicy', 'receiptSchemaVersion', 'appVersion', 'executableSha256']),
            after: pick(summaryFile.after, ['runId', 'appRevision', 'scriptsRevision', 'sourceSnapshotPolicy', 'receiptSchemaVersion', 'appVersion', 'executableSha256']) },
            outcomes: { before: summaryFile.before.findingCounts, after: summaryFile.after.findingCounts },
            note: 'A criterion Ntilde failed before the VT fix (5 values snapped x fg/bg = 10 unsupported) and passes after it (10 supported). Not a terminfo.dev case.' };
    }
    const counts = {};
    for (const item of publication.report.cases) counts[item.conclusion.outcome] = (counts[item.conclusion.outcome] ?? 0) + 1;
    return { ...base, run: runIdentity(summaryFile, publication.report), outcomes: counts,
        note: 'App-observed underline-color resolution, reported separately from the parent-derived expectation. Not a terminfo.dev case.' };
}

const byText = (a, b) => Number(a > b) - Number(a < b);
const sortedJson = list => JSON.stringify([...list].sort(byText));

/** Guards over one claim of one row. */
function claimProblems(inventory, row, claim, suiteNames, seenClaims) {
    const problems = [];
    const key = `${row.id}\u0000${claim.suite}`;
    if (seenClaims.has(key)) problems.push(`${row.id}: duplicate claim for suite ${claim.suite}.`);
    seenClaims.add(key);
    if (claim.supersedesInconclusive) {
        const previous = row.claims.find(item => item.suite === claim.supersedesInconclusive);
        if (!previous || previous === claim || previous.effect.verdict !== 'inconclusive' || claim.effect.verdict === 'inconclusive') {
            problems.push(`${row.id}: an effect reassessment must close a different inconclusive claim of the same case.`);
        }
    }
    if (claim.supersedesUnsupported) {
        const previous = row.claims.find(item => item.suite === claim.supersedesUnsupported);
        if (!previous || previous === claim || previous.effect.verdict !== 'unsupported' || claim.effect.verdict !== 'supported'
            || claim.supersedesInconclusive) {
            problems.push(`${row.id}: an unsupported reassessment needs distinct unsupported and supported claims of the same case.`);
        }
    }
    if (!suiteNames.has(claim.suite)) problems.push(`${row.id}: claim names unknown suite ${claim.suite}.`);
    if (!verdicts.includes(claim.pinned.verdict) || !verdicts.includes(claim.effect.verdict)) problems.push(`${row.id}: unknown verdict.`);
    for (const layer of claim.measuredLayers) if (!measuredLayerNames.includes(layer)) problems.push(`${row.id}: unknown measured layer ${layer}.`);
    const agree = claim.pinned.verdict === claim.effect.verdict;
    if (agree && claim.divergence) problems.push(`${row.id}: a divergence is recorded for agreeing verdicts.`);
    if (!agree && !claim.divergence) problems.push(`${row.id} (${claim.suite}): pinned and effect verdicts differ but no divergence is recorded; they must not be collapsed.`);
    if (claim.divergence && (claim.divergence.pinned !== claim.pinned.verdict || claim.divergence.effect !== claim.effect.verdict)) problems.push(`${row.id}: the divergence does not match the claim's verdicts.`);
    const suite = inventory.suites.find(item => item.suite === claim.suite);
    if (suite && claim.status === 'qualified' && suite.rederivation.status !== 'passed') problems.push(`${row.id}: counted as qualified without a passed rederivation of suite ${claim.suite}.`);
    // An aggregate claim is qualified only while the carrier publication it names was rederived too;
    // conversely, a claim left unqualified by a failed carrier is consistent, not a lost verdict.
    const carriers = claim.carrierSuites ?? [];
    for (const carrier of carriers) {
        if (!inventory.suites.some(item => item.suite === carrier)) problems.push(`${row.id}: suite ${claim.suite} names unknown carrier suite ${carrier}.`);
    }
    const failedCarriers = carriers.filter(name => inventory.suites.find(item => item.suite === name)?.rederivation.status !== 'passed');
    if (suite && claim.status === 'qualified' && failedCarriers.length > 0) problems.push(`${row.id}: counted as qualified while carrier suite ${failedCarriers.join(', ')} was not rederived.`);
    if (suite && claim.status !== 'qualified' && suite.rederivation.status === 'passed' && failedCarriers.length === 0) problems.push(`${row.id}: rederived suite ${claim.suite} left a claim unqualified.`);
    return problems;
}

function stockProblems(row, baseline) {
    const problems = [];
    // An id the stock collector could not grade (an ungraded collector diagnostic) may carry repaired-probe and effect evidence, but never a stock outcome.
    const ungraded = Object.hasOwn(baseline.ungradedDiagnostics ?? {}, row.id);
    const unregistered = isUnregistered(row.id, row.claims);
    if (!(row.id in baseline.outcomes) && !ungraded && !unregistered) problems.push(`${row.id}: not a case of the pinned stock baseline.`);
    if (ungraded && (row.stockOutcome !== null || row.stockStatus !== 'ungraded-collector-error')) problems.push(`${row.id}: an ungraded stock diagnostic has no stock outcome and must say so.`);
    if (unregistered && (ungraded || row.stockOutcome !== null || row.stockStatus !== 'ungraded-unregistered'
        || row.claims.some(claim => claim.pinned.verdict !== 'inconclusive'))) problems.push(`${row.id}: an unregistered case has no stock grade or pinned verdict.`);
    if (!ungraded && !unregistered && row.stockStatus !== undefined) problems.push(`${row.id}: only an ungraded case carries a stock status.`);
    if (row.stockOutcome !== (baseline.outcomes[row.id] ?? null)) problems.push(`${row.id}: stock outcome differs from the baseline.`);
    const reassessment = row.stockOutcome === 'unsupported' && row.claims.every(claim =>
        benchmarkSuites.some(suite => suite.suite === claim.suite && suite.stockUnsupportedCase === row.id));
    if (row.stockOutcome !== 'inconclusive' && !ungraded && !unregistered && !reassessment) problems.push(`${row.id}: qualification evidence can only cover stock-inconclusive cases (stock: ${row.stockOutcome}).`);
    return problems;
}

/** Guards over one benchmark row and its claims. */
function rowProblems(inventory, row, baseline, suiteNames, seenClaims) {
    const problems = stockProblems(row, baseline);
    if (row.claims.length === 0) problems.push(`${row.id}: no claim.`);
    if (/^(?:finding|ntilde)\./.test(row.id)) problems.push(`${row.id}: an Ntilde-specific id cannot be a benchmark id.`);
    for (const claim of row.claims) problems.push(...claimProblems(inventory, row, claim, suiteNames, seenClaims));
    const derived = rollup(row.claims);
    if (JSON.stringify(derived.pinned) !== JSON.stringify(row.pinned) || JSON.stringify(derived.effect) !== JSON.stringify(row.effect)) problems.push(`${row.id}: the pinned/effect roll-up differs from its claims.`);
    return problems;
}

/** Guards over one suite: its claims must be exactly its contract's case ids. */
function suiteProblems(inventory, suite, contracts, options) {
    const problems = [];
    const contract = contracts?.get(suite.suite);
    const claimed = inventory.benchmark.flatMap(row => row.claims.filter(claim => claim.suite === suite.suite).map(() => row.id));
    const retained = options.reportCaseIds?.get(suite.suite);
    if (retained && sortedJson(retained) !== sortedJson(suite.caseIds)) problems.push(`${suite.suite}: the retained report's case ids differ from the live contract's (lost or added case).`);
    if (contract && JSON.stringify(contract.caseIds) !== JSON.stringify(suite.caseIds)) problems.push(`${suite.suite}: contract ids differ from the recorded ones.`);
    if (sortedJson(claimed) !== sortedJson(suite.caseIds)) problems.push(`${suite.suite}: its claims are not exactly its contract's case ids (lost, added or duplicated case).`);
    if (claimed.length !== suite.caseCount) problems.push(`${suite.suite}: ${claimed.length} claims for ${suite.caseCount} retained cases.`);
    if (suite.evidence.files === 0) problems.push(`${suite.suite}: no retained evidence files.`);
    return problems;
}

/** Structural guards: duplicate counting, lost cases, unsupported promotion and pinned/effect collapse all throw. */
export function assertInventory(inventory, { baseline, contracts, ...options }) {
    const problems = [];
    const suiteNames = new Set(inventory.suites.map(suite => suite.suite));
    if (suiteNames.size !== inventory.suites.length) problems.push('A suite appears twice.');
    const ids = inventory.benchmark.map(row => row.id);
    if (new Set(ids).size !== ids.length) problems.push('A benchmark id is listed twice; multiple suites must be separate claims of one row.');
    const seenClaims = new Set();
    for (const row of inventory.benchmark) problems.push(...rowProblems(inventory, row, baseline, suiteNames, seenClaims));
    for (const suite of inventory.suites) problems.push(...suiteProblems(inventory, suite, contracts, options));
    const totals = totalsOf(inventory.benchmark, baseline);
    if (JSON.stringify(totals) !== JSON.stringify(inventory.totals)) problems.push('The recorded totals differ from the recomputed ones.');
    const allPassed = inventory.suites.every(suite => suite.rederivation.status === 'passed');
    if (allPassed && totals.suiteClaims !== inventory.suites.reduce((count, suite) => count + suite.caseCount, 0)) problems.push('Suite claims differ from the sum of suite case counts.');
    for (const diagnostic of inventory.ungradedDiagnostics) {
        if (diagnostic.graded !== false) problems.push(`${diagnostic.id}: a diagnostic must stay ungraded.`);
        if (diagnostic.suiteComplete !== false) problems.push(`${diagnostic.id}: the diagnostic's suite must be recorded as incomplete (suiteComplete=false).`);
    }
    if (problems.length) throw new Error(`Qualification inventory is inconsistent:\n- ${problems.join('\n- ')}`);
}

const short = (hash, length = 8) => (hash ? hash.slice(0, length) : 'n/a');
const code = text => `\`${text}\``;
const codeList = ids => ids.map(code).join(', ');

function diagnosticLine(diagnostic) {
    const complete = code(`suiteComplete=${diagnostic.suiteComplete}`);
    return `- ${code(diagnostic.id)}: ${diagnostic.kind} (${diagnostic.name}). Ungraded, ${complete}. It is not a graded stock case: it has no stock outcome and is in no stock count or remaining count. Where a repaired-probe suite qualifies it, that is a separate claim of that suite.`;
}

function totalsSection(inventory) {
    const { totals, stockBaseline } = inventory;
    const remaining = totals.remainingAgainstStockInconclusive;
    const allBaseline = totals.baseline;
    const multi = `${totals.idsWithMultipleClaims.length} (${codeList(totals.idsWithMultipleClaims)})`;
    const freshness = stockBaseline.freshness.split(';')[0];
    const baselineLine = `Baseline: stock run ${code(stockBaseline.stockCollectorRunId)} (${stockBaseline.measuredAt}, ${freshness}), ${allBaseline.allCases} graded cases: ${allBaseline.stockSupported} supported, ${allBaseline.stockUnsupported} unsupported, ${allBaseline.stockInconclusive} inconclusive. The remaining counts use the ${allBaseline.stockInconclusive} stock-inconclusive cases.`;
    const unsupportedLine = `Stock-unsupported cases with qualified reassessments: ${codeList(totals.reassessedStockUnsupportedIds)}. The frozen stock collector recorded ${codeList(stockBaseline.stockUnsupported)} as unsupported. The reassessments count toward owned evidence totals, and the stock totals and stock-inconclusive remaining counts keep their original basis.`;
    const unsupportedIds = totals.effectUnsupportedPinnedInconclusiveIds;
    return ['## Totals', '', '| Measure | Value |', '|---|---:|',
        `| Unique benchmark ids with qualified retained effect evidence (any decided verdict) | ${totals.uniqueBenchmarkIds} |`,
        `| Suite claims (an id covered by two suites has two claims) | ${totals.suiteClaims} |`,
        `| Ids with more than one claim | ${multi} |`,
        `| Effect contract supported | ${totals.effectSupportedIds} |`,
        `| Effect contract unsupported (measured, retained, not supported) | ${totals.effectUnsupportedIds} |`,
        `| Supported by both the pinned probe and the effect contract | ${totals.pinnedAndEffectSupportedIds} |`,
        `| Effect supported, pinned verdict inconclusive | ${totals.effectSupportedPinnedInconclusiveIds.length} |`,
        `| Effect unsupported, pinned verdict inconclusive | ${unsupportedIds.length} |`, '',
        'The pinned and effect verdicts are different measurements and stay separate fields. Where the effect contract decides what the pinned probe cannot, the divergence is recorded, never absorbed into one grade. An id whose suites disagree is rolled up as pinned-supported when any claim\'s pinned probe decided supported (`pinned.best`) and keeps every per-claim verdict.', '',
        'A qualified reassessment can supersede an explicitly named prior inconclusive or unsupported effect. Both claims remain in the inventory, with the current effect derived from the qualified reassessment.', '',
        'An unsupported effect verdict is a measured result: the id is counted among the qualified ids and claims (its evidence was rederived), is **not** counted as effect-supported, pinned-supported or as any stock, Core or common-harness improvement, and never lowers a stock grade.', '',
        `Effect supported but pinned inconclusive: ${codeList(totals.effectSupportedPinnedInconclusiveIds)}.`, '',
        `Effect unsupported, pinned inconclusive (by design): ${codeList(unsupportedIds)}.`, '',
        '## Remaining cases against an explicit baseline', '', baselineLine, '',
        '| Remaining | Count |', '|---|---:|',
        `| Not effect-supported, \`effectUnqualified\` (${allBaseline.stockInconclusive} − ${totals.effectSupportedOfStockInconclusive}) | ${remaining.effectUnqualified} |`,
        `| of which measured, effect unsupported | ${remaining.effectMeasuredUnsupported} |`,
        `| of which measured, another non-supported verdict | ${remaining.effectMeasuredOther} |`,
        `| of which not measured (no qualified effect evidence) | ${remaining.effectNotMeasured} |`,
        `| Not pinned-supported (${allBaseline.stockInconclusive} − ${totals.pinnedSupportedOfStockInconclusive}) | ${remaining.notPinnedSupported} |`, '',
        '`effectUnqualified` is every stock-inconclusive id without a supported effect verdict. It splits into exactly three states that must not be conflated: *measured and unsupported* (retained evidence says the behavior is absent or diverges), *measured with another non-supported verdict*, and *not measured* (no qualified evidence at all). Only the last is "not yet qualified".', '',
        ...(totals.ungradedStockIdsWithEvidence.length ? [`Ungraded stock ids with qualified effect evidence: ${codeList(totals.ungradedStockIdsWithEvidence)}. They have no stock outcome, so they are in neither the stock-inconclusive baseline nor the remaining counts above.`, ''] : []),
        unsupportedLine, '', '### Ungraded diagnostic', '',
        ...inventory.ungradedDiagnostics.map(diagnosticLine)];
}

function suitesSection(inventory) {
    const lines = ['', '## Suites and retained evidence', '',
        '| Suite | Cases | Contracts | Rederivation | Receipt | App revision | Policy | Evidence files | Evidence SHA-256 |', '|---|---:|---:|---|---:|---|---|---:|---|'];
    for (const suite of inventory.suites) {
        const policy = suite.run.sourceSnapshotPolicy?.replace('readonly-owned-source-graph-', '') ?? 'n/a';
        lines.push(`| ${code(suite.suite)} | ${suite.caseCount} | v${suite.contractsVersion} | ${suite.rederivation.status} | ${suite.receipt?.schemaVersion ?? 'n/a'} | ${code(short(suite.run.appRevision, 8))} | ${policy} | ${suite.evidence.files} | ${code(short(suite.evidence.sha256))} |`);
    }
    lines.push('', 'Each suite is rederived by its publication test (`node --test scripts/terminfo/<suite>-publication.test.mjs`), which rebuilds the retained report from the retained journals through the live grading module and compares it byte for byte. Declarations and unit tests alone are not counted as qualification.', '');
    return lines;
}

function stockRunCell(stock) {
    if (stock?.runId) return code(short(stock.runId));
    if (stock?.rawSha256) return `raw ${code(short(stock.rawSha256))}`;
    return 'n/a';
}

function stockSection(inventory) {
    const lines = ['## Stock collector counts', '',
        'Stock grades are never rewritten by owned evidence. Each publication records its own stock counts; `basis` says whether they were measured in that run.', '',
        '| Suite | Basis | Stock run | Counts (inconclusive/supported/unsupported) | Collector source |', '|---|---|---|---|---|'];
    for (const suite of inventory.suites) {
        const stock = suite.stock;
        const counts = stock?.counts ? `${stock.counts.inconclusive}/${stock.counts.supported}/${stock.counts.unsupported}` : 'carried (see note)';
        const source = stock?.sourceRevision ? code(short(stock.sourceRevision)) : 'n/a';
        lines.push(`| ${code(suite.suite)} | ${stock?.basis ?? 'none'} | ${stockRunCell(stock)} | ${counts} | ${source} |`);
    }
    const { stockBaseline } = inventory;
    const rawDigest = `${stockBaseline.rawSha256.slice(0, 12)}…`;
    lines.push('', `The baseline run itself is retained as a case-id to outcome map in [${code(stockBaselineFile)}](${stockBaselineFile}); its raw output is git-ignored and not in the repository (${code(rawDigest)}). Profile: macOS, Ntilde ${stockBaseline.target.version} (identity ${code(stockBaseline.identity)}, operator supplied), no outer terminal or mux, default settings.`,
        'The stock collector reports `suiteComplete=false` in every run.', '');
    return lines;
}

function benchmarkSection(inventory) {
    const lines = ['## Benchmark ids', '', '| Id | Stock | Pinned | Effect | Layers | Suites | Divergence |', '|---|---|---|---|---|---|---|'];
    for (const row of inventory.benchmark) {
        const layers = [...new Set(row.claims.flatMap(claim => claim.measuredLayers))].join(' + ');
        const divergence = row.claims.filter(claim => claim.divergence).map(claim => {
            const derived = claim.divergence.recordedInReport ? '' : ' (derived)';
            return `${claim.suite}: ${claim.divergence.kind}${derived}`;
        }).join('; ') || '-';
        const pinned = row.pinned.byClaim.length > 1 ? row.pinned.byClaim.map(entry => `${entry.suite}=${entry.verdict}`).join(', ') : row.pinned.best;
        lines.push(`| ${code(row.id)} | ${row.stockOutcome ?? 'ungraded'} | ${pinned} | ${row.effect.verdict} | ${layers} | ${row.claims.map(claim => claim.suite).join(', ')} | ${divergence} |`);
    }
    return lines;
}

function findingsSection(inventory) {
    const lines = ['', '## Ntilde-specific findings (not benchmark ids)', ''];
    for (const finding of inventory.findings) {
        lines.push(`- ${code(finding.suite)} (${finding.caseIds.length} cases, contracts v${finding.contractsVersion}, rederivation ${finding.rederivation.status}): ${finding.note} Layer: ${finding.measuredLayer}.`);
    }
    lines.push('', 'Controls and aggregate summaries inside each publication are retained in their journals and are not benchmark ids; they are not counted here.', '',
        '## Guards', '',
        '`assertInventory` (run on every generation and by `scripts/terminfo/qualification-inventory.test.mjs`) refuses: a benchmark id listed twice or claimed twice by one suite; a retained report whose case ids differ from the live contract (lost or added case); a claim outside the eligible stock-inconclusive cases, repaired stock diagnostics, explicitly admitted catalogue rows absent from the collector, and stock-unsupported reassessments; an Ntilde finding among benchmark ids; a pinned/effect difference without a recorded divergence; a qualified claim whose suite was not rederived; and recorded totals that differ from the recomputed ones.', '');
    return lines;
}

/** The readable summary. Generated, never edited by hand. */
export function renderSummary(inventory) {
    const pinnedHash = `${short(inventory.pinned.bundleSha256)}…`;
    const head = ['# Terminfo qualification inventory (2026-11-09)', '',
        'Generated by `node scripts/terminfo-inventory.mjs --write --rederive` from the merged contract modules and the retained publications; do not edit by hand.',
        'Machine-readable form: [`2026-11-09-qualification-inventory.json`](2026-11-09-qualification-inventory.json). It consolidates the evidence already published; it adds no measurement and rewrites no grade.', '',
        `Pinned collector: ${code(inventory.pinned.package)}, bundle SHA-256 ${code(pinnedHash)}, probeHash ${code(inventory.pinned.probeHash)}.`, ''];
    return [...head, ...totalsSection(inventory), ...suitesSection(inventory), ...stockSection(inventory), ...benchmarkSection(inventory), ...findingsSection(inventory)].join('\n');
}

export const inventoryPaths = (root = defaultQaRoot) => ({ json: join(root, inventoryFiles.json), markdown: join(root, inventoryFiles.markdown) });
export const serialize = inventory => `${JSON.stringify(inventory, null, 2)}\n`;

