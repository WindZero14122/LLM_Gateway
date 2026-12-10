using System.Text.Json;

namespace LLMGateway.App;

internal static class SidebarProgressCheckScript
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    public static string BuildPreflightScript(SidebarDotRoomAdapterSpec spec, ParsedDotChatRoute route)
    {
        ArgumentNullException.ThrowIfNull(spec);
        ArgumentNullException.ThrowIfNull(route);

        var configJson = JsonSerializer.Serialize(new ScriptConfig(
            Mode: "preflight",
            ExactText: SidebarProgressCheckRoutePolicy.ExactMessage,
            Origin: route.Origin,
            Pathname: route.Pathname,
            Search: route.Search,
            ExpectedTimeOrigin: null,
            ExpectedRoomMarker: null,
            AttemptId: null,
            ComposerRootSelector: spec.ComposerRootSelector,
            ComposerBodySelector: spec.ComposerBodySelector,
            EditorSelector: spec.EditorSelector,
            AttachmentsContainerSelector: spec.AttachmentsContainerSelector,
            TrailingControlsSelector: spec.TrailingControlsSelector,
            SubmitButtonSelector: spec.SubmitButtonSelector,
            ArticleSelector: spec.ArticleSelector,
            MessageIdAttribute: spec.MessageIdAttribute,
            MessageIdMarkerToken: spec.MessageIdMarkerToken), JsonOptions);

        return BuildScriptFromConfig(configJson);
    }

    public static string BuildSendScript(SidebarDotRoomAdapterSpec spec, PinnedSidebarProgressTarget target, string attemptId, string mode = "send")
    {
        ArgumentNullException.ThrowIfNull(spec);
        ArgumentNullException.ThrowIfNull(target);

        var configJson = JsonSerializer.Serialize(new ScriptConfig(
            Mode: mode,
            ExactText: SidebarProgressCheckRoutePolicy.ExactMessage,
            Origin: target.Route.Origin,
            Pathname: target.Route.Pathname,
            Search: target.Route.Search,
            ExpectedTimeOrigin: target.DocumentTimeOrigin,
            ExpectedRoomMarker: target.VerifiedRoomMarker,
            AttemptId: attemptId,
            ComposerRootSelector: spec.ComposerRootSelector,
            ComposerBodySelector: spec.ComposerBodySelector,
            EditorSelector: spec.EditorSelector,
            AttachmentsContainerSelector: spec.AttachmentsContainerSelector,
            TrailingControlsSelector: spec.TrailingControlsSelector,
            SubmitButtonSelector: spec.SubmitButtonSelector,
            ArticleSelector: spec.ArticleSelector,
            MessageIdAttribute: spec.MessageIdAttribute,
            MessageIdMarkerToken: spec.MessageIdMarkerToken), JsonOptions);

        return BuildScriptFromConfig(configJson);
    }

    public static SidebarProgressCheckScriptResult ParseScriptResult(string? rawJson)
    {
        if (string.IsNullOrWhiteSpace(rawJson))
        {
            return new SidebarProgressCheckScriptResult(false, "script_empty_result", null, null, false);
        }

        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.String)
            {
                var inner = root.GetString();
                if (string.IsNullOrWhiteSpace(inner))
                {
                    return new SidebarProgressCheckScriptResult(false, "script_empty_result", null, null, false);
                }

                using var innerDoc = JsonDocument.Parse(inner);
                return ParseObjectElement(innerDoc.RootElement);
            }

            if (root.ValueKind == JsonValueKind.Object)
            {
                return ParseObjectElement(root);
            }
        }
        catch (JsonException)
        {
            // Fall through to fail-closed invalid result.
        }

        return new SidebarProgressCheckScriptResult(false, "script_invalid_result", null, null, false);
    }

    private static SidebarProgressCheckScriptResult ParseObjectElement(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            return new SidebarProgressCheckScriptResult(false, "script_invalid_result", null, null, false);
        }

        var ok = root.TryGetProperty("ok", out var okProp) && okProp.ValueKind == JsonValueKind.True;
        var code = root.TryGetProperty("code", out var codeProp) && codeProp.ValueKind == JsonValueKind.String
            ? codeProp.GetString() ?? "script_unknown_code"
            : "script_missing_code";
        var roomMarker = root.TryGetProperty("roomMarker", out var markerProp) && markerProp.ValueKind == JsonValueKind.String
            ? markerProp.GetString()
            : null;
        double? timeOrigin = root.TryGetProperty("timeOrigin", out var timeProp) &&
                             timeProp.ValueKind == JsonValueKind.Number &&
                             timeProp.TryGetDouble(out var parsedTime) &&
                             double.IsFinite(parsedTime)
            ? parsedTime
            : null;
        var hardInvalidation = root.TryGetProperty("hardInvalidation", out var hardProp) &&
                               hardProp.ValueKind == JsonValueKind.True;
        var articleCount = root.TryGetProperty("articleCount", out var countProp) &&
                           countProp.ValueKind == JsonValueKind.Number &&
                           countProp.TryGetInt32(out var parsedCount) &&
                           parsedCount >= 0
            ? parsedCount
            : 0;

        return new SidebarProgressCheckScriptResult(ok, code, roomMarker, timeOrigin, hardInvalidation, articleCount);
    }

    private static string BuildScriptFromConfig(string configJson)
    {
        return $$"""
(() => {
  'use strict';
  const cfg = {{configJson}};
  const fail = (code, hardInvalidation = false, roomMarker = null, timeOrigin = null, articleCount = 0) =>
    ({ ok: false, code, roomMarker, timeOrigin, hardInvalidation, articleCount });

  const pendingSym = Symbol.for('llmgw.progressCheck.pending');
  if (cfg.mode === 'finish' || cfg.mode === 'abort') {
    const pending = document[pendingSym];
    if (!pending || pending.id !== cfg.attemptId || typeof pending.finish !== 'function')
      return fail('pending_edit_missing', true);
    delete document[pendingSym];
    return pending.finish(cfg.mode === 'finish');
  }

  const compSym = Symbol.for('llmgw.progressCheck.composing');
  const compHookSym = Symbol.for('llmgw.progressCheck.compositionHooked');
  if (typeof document !== 'undefined' && document && !document[compHookSym]) {
    Object.defineProperty(document, compHookSym, { value: true, configurable: false, enumerable: false });
    Object.defineProperty(document, compSym, { value: false, writable: true, configurable: false, enumerable: false });
    document.addEventListener('compositionstart', () => { document[compSym] = true; }, true);
    document.addEventListener('compositionend', () => { document[compSym] = false; }, true);
    document.addEventListener('compositioncancel', () => { document[compSym] = false; }, true);
  }

  const escapeRegExp = (value) => String(value).replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
  const articleIdPattern = new RegExp(
    '^([A-Za-z0-9][A-Za-z0-9._:-]{0,127})~([A-Za-z0-9][A-Za-z0-9._:-]{0,127})~' +
    escapeRegExp(cfg.messageIdMarkerToken) +
    '~([A-Za-z0-9][A-Za-z0-9._:-]{0,127})$'
  );

  const isVisible = (el) => {
    if (!el || el.isConnected === false) return false;
    if (el.hidden) return false;
    if (typeof el.getAttribute === 'function') {
      const ariaHidden = el.getAttribute('aria-hidden');
      if (ariaHidden && ariaHidden.toLowerCase() === 'true') return false;
    }
    if (typeof window !== 'undefined' && typeof window.getComputedStyle === 'function') {
      const style = window.getComputedStyle(el);
      if (style && (style.display === 'none' || style.visibility === 'hidden')) return false;
    }
    if (typeof el.getClientRects === 'function') {
      const rects = el.getClientRects();
      if (!rects || rects.length === 0) return false;
    }
    return true;
  };

  const isDisabled = (el) => {
    if (!el) return true;
    if (el.disabled === true || el.readOnly === true) return true;
    if (typeof el.getAttribute === 'function') {
      const ariaDisabled = el.getAttribute('aria-disabled');
      if (ariaDisabled && ariaDisabled.toLowerCase() === 'true') return true;
      const ariaReadOnly = el.getAttribute('aria-readonly');
      if (ariaReadOnly && ariaReadOnly.toLowerCase() === 'true') return true;
      const ariaBusy = el.getAttribute('aria-busy');
      if (ariaBusy && ariaBusy.toLowerCase() === 'true') return true;
    }
    return false;
  };

  const isContentEditableEditor = (el) => {
    if (!el || (typeof el.tagName === 'string' && el.tagName.toUpperCase() === 'TEXTAREA')) return false;
    if (el.isContentEditable === true) return true;
    if (typeof el.getAttribute === 'function') {
      const attr = el.getAttribute('contenteditable');
      if (attr !== null && attr.toLowerCase() === 'true') return true;
    }
    return el.contentEditable === 'true';
  };

  const isBlankParagraphOnly = (editor) => {
    const rawText = typeof editor.textContent === 'string' ? editor.textContent : '';
    if (rawText.replace(/\n/g, '').length > 0) return false;

    const childNodes = editor.childNodes || [];
    if (childNodes.length === 0) return false;

    let pCount = 0;
    for (let i = 0; i < childNodes.length; i += 1) {
      const child = childNodes[i];
      if (child.nodeType !== 1) return false;
      const tag = typeof child.tagName === 'string' ? child.tagName.toUpperCase() : '';
      if (tag === 'P') {
        pCount += 1;
        if (pCount > 1) return false;
        const inner = child.childNodes || [];
        if (inner.length === 1) {
          const innerTag = inner[0].nodeType === 1 && typeof inner[0].tagName === 'string'
            ? inner[0].tagName.toUpperCase()
            : '';
          if (innerTag !== 'BR' || (inner[0].childNodes && inner[0].childNodes.length > 0)) return false;
        } else if (inner.length > 1) {
          return false;
        }
      } else if (tag === 'BR' && childNodes.length === 1) {
        if (child.childNodes && child.childNodes.length > 0) return false;
      } else {
        return false;
      }
    }
    return true;
  };

  const isEditorStructurallyEmpty = (editor) => {
    if (!isContentEditableEditor(editor)) return false;
    const rawText = typeof editor.textContent === 'string' ? editor.textContent : '';
    if (rawText.replace(/\n/g, '').length > 0) return false;

    const childNodes = editor.childNodes || [];
    if (childNodes.length === 0) return true;
    return isBlankParagraphOnly(editor);
  };

  const normalizeEditorText = (editor) => {
    const raw = typeof editor.textContent === 'string' ? editor.textContent : '';
    return raw.replace(/\u200B/g, '').replace(/\n/g, '');
  };

  const hasCollapsedSelectionInsideEditor = (editor) => {
    if (typeof window === 'undefined' || typeof window.getSelection !== 'function') return false;
    const sel = window.getSelection();
    if (!sel || sel.rangeCount !== 1 || sel.isCollapsed !== true) return false;
    const anchor = sel.anchorNode;
    const focus = sel.focusNode;
    if (!anchor || !focus || typeof editor.contains !== 'function') return false;
    return editor.contains(anchor) && editor.contains(focus);
  };

  const isAttachmentsContainerEmpty = (attachmentsEl) => {
    if (attachmentsEl.children && attachmentsEl.children.length > 0) return false;
    const nodes = attachmentsEl.childNodes || [];
    for (let i = 0; i < nodes.length; i += 1) {
      const node = nodes[i];
      if (node.nodeType === 1) return false;
      if (node.nodeType === 3 && typeof node.nodeValue === 'string' && node.nodeValue.trim().length > 0) return false;
    }
    const text = typeof attachmentsEl.textContent === 'string' ? attachmentsEl.textContent.trim() : '';
    return text.length === 0;
  };

  const verifyScopedRoomAndRoute = (expectedMain) => {
    if (typeof location === 'undefined' || !location || typeof document === 'undefined' || !document) {
      return fail('dom_unavailable', true);
    }

    if (location.protocol !== 'https:' ||
        String(location.hostname || '').toLowerCase() !== 'chatgpt.com' ||
        String(location.port || '') !== '' ||
        location.origin !== cfg.origin ||
        location.pathname !== cfg.pathname ||
        location.search !== cfg.search) {
      return fail('route_mismatch', true);
    }

    const timeOrigin = typeof performance !== 'undefined' && performance && Number.isFinite(performance.timeOrigin)
      ? performance.timeOrigin
      : null;
    if (timeOrigin === null) {
      return fail('time_origin_unavailable', true);
    }
    if (cfg.mode === 'send' && (cfg.expectedTimeOrigin === null || Math.abs(timeOrigin - cfg.expectedTimeOrigin) >= 1)) {
      return fail('document_changed', true, null, timeOrigin);
    }

    const composerRoots = document.querySelectorAll(cfg.composerRootSelector);
    if (!composerRoots || composerRoots.length !== 1) {
      return fail(composerRoots && composerRoots.length > 1 ? 'composer_ambiguous' : 'composer_missing', false, null, timeOrigin);
    }
    const composerRoot = composerRoots[0];
    const main = typeof composerRoot.closest === 'function' ? composerRoot.closest('main') : null;
    if (!main || !isVisible(main) || isDisabled(main)) {
      return fail('main_scope_missing', true, null, timeOrigin);
    }
    if (expectedMain && main !== expectedMain) {
      return fail('main_scope_changed', true, null, timeOrigin);
    }

    const articles = main.querySelectorAll(cfg.articleSelector);
    const articleCount = articles ? articles.length : 0;
    if (articleCount === 0) {
      return fail('room_articles_missing', true, null, timeOrigin, 0);
    }

    let derivedRoomId = null;
    for (let i = 0; i < articleCount; i += 1) {
      const rawId = typeof articles[i].getAttribute === 'function'
        ? articles[i].getAttribute(cfg.messageIdAttribute)
        : null;
      const trimmedId = typeof rawId === 'string' ? rawId.trim() : '';
      const match = articleIdPattern.exec(trimmedId);
      if (!match || match[1] !== match[2]) {
        return fail('room_article_unrecognized', true, null, timeOrigin, articleCount);
      }
      if (derivedRoomId === null) {
        derivedRoomId = match[1];
      } else if (derivedRoomId !== match[1]) {
        return fail('room_id_conflict', true, null, timeOrigin, articleCount);
      }
    }

    if (!derivedRoomId) {
      return fail('room_articles_missing', true, null, timeOrigin, articleCount);
    }
    if (cfg.mode === 'send' && derivedRoomId !== cfg.expectedRoomMarker) {
      return fail('room_id_mismatch', true, null, timeOrigin, articleCount);
    }

    return { ok: true, roomMarker: derivedRoomId, timeOrigin, articleCount, main, composerRoot };
  };

  const verifyState = (
    requireFocus,
    submitRequirement,
    expectedExactText,
    expectedMain,
    expectedComposerRoot,
    expectedComposerBody,
    expectedAttachmentsEl,
    expectedEditor,
    expectedTrailingControls,
    expectedSubmit) => {
    const scope = verifyScopedRoomAndRoute(expectedMain);
    if (!scope.ok) return scope;

    const { roomMarker: derivedRoomId, timeOrigin, articleCount, main, composerRoot } = scope;
    if (document.readyState !== 'complete') {
      return fail('document_not_ready', false, null, timeOrigin, articleCount);
    }
    if (requireFocus) {
      if (document.visibilityState !== 'visible') {
        return fail('document_hidden', false, null, timeOrigin, articleCount);
      }
      if (typeof document.hasFocus !== 'function' || document.hasFocus() !== true) {
        return fail('document_not_focused', false, null, timeOrigin, articleCount);
      }
    }

    if (!isVisible(composerRoot) || isDisabled(composerRoot)) {
      return fail('composer_unavailable', false, derivedRoomId, timeOrigin, articleCount);
    }
    if (expectedComposerRoot && composerRoot !== expectedComposerRoot) {
      return fail('composer_changed', false, derivedRoomId, timeOrigin, articleCount);
    }

    const streamingIndicators = main.querySelectorAll('[data-message-streaming="true"], [data-streaming="true"]');
    for (let i = 0; i < streamingIndicators.length; i += 1) {
      if (isVisible(streamingIndicators[i])) {
        return fail('streaming_active', false, derivedRoomId, timeOrigin, articleCount);
      }
    }
    const stopButtons = composerRoot.querySelectorAll('button[aria-label*="Stop" i], button[data-testid*="stop" i]');
    for (let i = 0; i < stopButtons.length; i += 1) {
      if (isVisible(stopButtons[i])) {
        return fail('streaming_active', false, derivedRoomId, timeOrigin, articleCount);
      }
    }

    const composerBodies = composerRoot.querySelectorAll(cfg.composerBodySelector);
    if (!composerBodies || composerBodies.length === 0) {
      return fail('composer_body_missing', false, derivedRoomId, timeOrigin, articleCount);
    }
    if (composerBodies.length !== 1) {
      return fail('composer_body_ambiguous', false, derivedRoomId, timeOrigin, articleCount);
    }
    const composerBody = composerBodies[0];
    if (!isVisible(composerBody) || isDisabled(composerBody)) {
      return fail('composer_body_unavailable', false, derivedRoomId, timeOrigin, articleCount);
    }
    if (expectedComposerBody && composerBody !== expectedComposerBody) {
      return fail('composer_body_changed', false, derivedRoomId, timeOrigin, articleCount);
    }

    const attachmentContainers = composerBody.querySelectorAll(cfg.attachmentsContainerSelector);
    if (!attachmentContainers || attachmentContainers.length === 0) {
      return fail('attachments_scope_missing', false, derivedRoomId, timeOrigin, articleCount);
    }
    if (attachmentContainers.length !== 1) {
      return fail('attachments_scope_ambiguous', false, derivedRoomId, timeOrigin, articleCount);
    }
    const attachmentsEl = attachmentContainers[0];
    if (attachmentsEl.isConnected === false) {
      return fail('attachments_scope_missing', false, derivedRoomId, timeOrigin, articleCount);
    }
    if (expectedAttachmentsEl && attachmentsEl !== expectedAttachmentsEl) {
      return fail('attachments_scope_changed', false, derivedRoomId, timeOrigin, articleCount);
    }
    if (!isAttachmentsContainerEmpty(attachmentsEl)) {
      return fail('attachments_present', false, derivedRoomId, timeOrigin, articleCount);
    }
    const fileInputs = composerRoot.querySelectorAll('input[type="file"]');
    for (let i = 0; i < fileInputs.length; i += 1) {
      const files = fileInputs[i].files;
      if (files && files.length > 0) {
        return fail('attachments_present', false, derivedRoomId, timeOrigin, articleCount);
      }
    }

    const editors = composerBody.querySelectorAll(cfg.editorSelector);
    if (!editors || editors.length === 0) {
      return fail('editor_missing', false, derivedRoomId, timeOrigin, articleCount);
    }
    if (editors.length !== 1) {
      return fail('editor_ambiguous', false, derivedRoomId, timeOrigin, articleCount);
    }
    const editor = editors[0];
    if (!isVisible(editor) || isDisabled(editor)) {
      return fail('editor_unavailable', false, derivedRoomId, timeOrigin, articleCount);
    }
    if (expectedEditor && editor !== expectedEditor) {
      return fail('editor_changed', false, derivedRoomId, timeOrigin, articleCount);
    }
    if (!isContentEditableEditor(editor)) {
      return fail('editor_unknown_type', false, derivedRoomId, timeOrigin, articleCount);
    }
    const allEditable = composerRoot.querySelectorAll('[contenteditable="true"], textarea');
    if (allEditable && (allEditable.length !== 1 || allEditable[0] !== editor)) {
      return fail('editor_ambiguous', false, derivedRoomId, timeOrigin, articleCount);
    }

    const editorComposing = typeof editor.getAttribute === 'function' && editor.getAttribute('data-composing') === 'true';
    const bodyComposing = typeof composerBody.getAttribute === 'function' && composerBody.getAttribute('data-composing') === 'true';
    const rootComposing = typeof composerRoot.getAttribute === 'function' && composerRoot.getAttribute('data-composing') === 'true';
    if (document[compSym] === true || editorComposing || bodyComposing || rootComposing) {
      return fail('composition_active', false, derivedRoomId, timeOrigin, articleCount);
    }

    if (requireFocus) {
      const active = document.activeElement;
      const focused = active === editor || (active && typeof editor.contains === 'function' && editor.contains(active));
      if (!focused) {
        return fail('editor_not_focused', false, derivedRoomId, timeOrigin, articleCount);
      }
    }

    if (expectedExactText !== null && normalizeEditorText(editor) !== expectedExactText) {
      return fail('text_mismatch', false, derivedRoomId, timeOrigin, articleCount);
    }

    const trailingContainers = composerRoot.querySelectorAll(cfg.trailingControlsSelector);
    if (!trailingContainers || trailingContainers.length === 0) {
      return fail('trailing_controls_missing', false, derivedRoomId, timeOrigin, articleCount);
    }
    if (trailingContainers.length !== 1) {
      return fail('trailing_controls_ambiguous', false, derivedRoomId, timeOrigin, articleCount);
    }
    const trailingControls = trailingContainers[0];
    if (!isVisible(trailingControls)) {
      return fail('trailing_controls_unavailable', false, derivedRoomId, timeOrigin, articleCount);
    }
    if (expectedTrailingControls && trailingControls !== expectedTrailingControls) {
      return fail('trailing_controls_changed', false, derivedRoomId, timeOrigin, articleCount);
    }

    const submits = trailingControls.querySelectorAll(cfg.submitButtonSelector);
    if (!submits || submits.length === 0) {
      return fail('submit_missing', false, derivedRoomId, timeOrigin, articleCount);
    }
    if (submits.length !== 1) {
      return fail('submit_ambiguous', false, derivedRoomId, timeOrigin, articleCount);
    }
    const submitButton = submits[0];
    if (!isVisible(submitButton)) {
      return fail('submit_not_visible', false, derivedRoomId, timeOrigin, articleCount);
    }
    if (expectedSubmit && submitButton !== expectedSubmit) {
      return fail('submit_changed', false, derivedRoomId, timeOrigin, articleCount);
    }
    if (submitRequirement === 'must_be_disabled' && !isDisabled(submitButton)) {
      return fail('submit_already_enabled', false, derivedRoomId, timeOrigin, articleCount);
    }
    if (submitRequirement === 'must_be_enabled' && isDisabled(submitButton)) {
      return fail('submit_disabled', false, derivedRoomId, timeOrigin, articleCount);
    }

    return {
      ok: true,
      roomMarker: derivedRoomId,
      timeOrigin,
      articleCount,
      main,
      composerRoot,
      composerBody,
      attachmentsEl,
      editor,
      trailingControls,
      submitButton
    };
  };

  const pre = verifyState(cfg.mode === 'send', 'must_be_disabled', null, null, null, null, null, null, null, null);
  if (!pre.ok) return pre;

  if (!isEditorStructurallyEmpty(pre.editor)) {
    return fail('draft_present', false, pre.roomMarker, pre.timeOrigin, pre.articleCount);
  }

  if (cfg.mode === 'preflight') {
    return {
      ok: true,
      code: 'preflight_ok',
      roomMarker: pre.roomMarker,
      timeOrigin: pre.timeOrigin,
      articleCount: pre.articleCount,
      hardInvalidation: false
    };
  }

  if (typeof document.execCommand !== 'function') {
    return fail('native_edit_unavailable', false, null, pre.timeOrigin, pre.articleCount);
  }
  if (!hasCollapsedSelectionInsideEditor(pre.editor)) {
    return fail('selection_not_in_editor', false, null, pre.timeOrigin, pre.articleCount);
  }

  let inserted = false;
  try {
    inserted = document.execCommand('insertText', false, cfg.exactText) === true;
  } catch (_) {
    inserted = false;
  }

  if (!inserted && isEditorStructurallyEmpty(pre.editor)) {
    return fail('native_insert_rejected', false, null, pre.timeOrigin, pre.articleCount);
  }

  const verifyPost = () => verifyState(
    true, 'must_be_enabled', cfg.exactText,
    pre.main, pre.composerRoot, pre.composerBody, pre.attachmentsEl, pre.editor,
    pre.trailingControls, pre.submitButton);

  const click = (post) => {
    post.submitButton.click();
    return {
      ok: true, code: 'send_triggered', roomMarker: post.roomMarker,
      timeOrigin: post.timeOrigin, articleCount: post.articleCount, hardInvalidation: false
    };
  };

  const post = verifyPost();
  if (inserted && post.ok) return click(post);

  // React may enable Send in a later event turn. Only the owning host can
  // finish this attempt; this closure never schedules a click itself.
  if (inserted && post.code === 'submit_disabled' && cfg.attemptId &&
      normalizeEditorText(pre.editor) === cfg.exactText && !document[pendingSym]) {
    let userEdited = false;
    const onEdit = () => { userEdited = true; };
    document.addEventListener('beforeinput', onEdit, true);
    document.addEventListener('input', onEdit, true);
    document.addEventListener('compositionstart', onEdit, true);
    const expiresAt = Date.now() + 1500;
    const finish = (allowSend) => {
      document.removeEventListener('beforeinput', onEdit, true);
      document.removeEventListener('input', onEdit, true);
      document.removeEventListener('compositionstart', onEdit, true);
      if (userEdited) return fail('post_insert_user_edit', true);
      const current = verifyPost();
      if (allowSend && Date.now() <= expiresAt && current.ok) return click(current);
      return undo(current.ok ? fail('send_cancelled') : current);
    };
    Object.defineProperty(document, pendingSym, {
      value: { id: cfg.attemptId, finish }, configurable: true, enumerable: false
    });
    return { ok: true, code: 'send_pending', roomMarker: pre.roomMarker,
      timeOrigin: pre.timeOrigin, articleCount: pre.articleCount, hardInvalidation: false };
  }

  return undo(post);

  function undo(post) {
    // Post-failure / non-empty editor: re-verify same room, document, composerRoot and unique current editor before any undo.
    const sameScope = verifyScopedRoomAndRoute(pre.main);
    const currentBodies = sameScope.ok && sameScope.composerRoot === pre.composerRoot
      ? pre.composerRoot.querySelectorAll(cfg.composerBodySelector)
      : null;
    const currentEditors = currentBodies && currentBodies.length === 1 && currentBodies[0] === pre.composerBody
      ? pre.composerBody.querySelectorAll(cfg.editorSelector)
      : null;
    const currentAllEditable = sameScope.ok && sameScope.composerRoot === pre.composerRoot
      ? pre.composerRoot.querySelectorAll('[contenteditable="true"], textarea')
      : null;
    const sameCurrentEditor = !!(sameScope.ok &&
        sameScope.composerRoot === pre.composerRoot &&
        pre.composerRoot.isConnected !== false &&
        pre.editor.isConnected !== false &&
        currentBodies && currentBodies.length === 1 && currentBodies[0] === pre.composerBody &&
        currentEditors && currentEditors.length === 1 && currentEditors[0] === pre.editor &&
        currentAllEditable && currentAllEditable.length === 1 && currentAllEditable[0] === pre.editor);

    if (!sameCurrentEditor) {
      return fail(
        'post_insert_' + (!sameScope.ok ? sameScope.code : (post.ok ? 'editor_changed' : post.code)),
        true,
        null,
        pre.timeOrigin,
        pre.articleCount);
    }

    if (isEditorStructurallyEmpty(pre.editor)) {
      const code = inserted ? ('post_insert_' + post.code) : 'native_insert_rejected';
      return fail(code, post.hardInvalidation, null, sameScope.timeOrigin, sameScope.articleCount);
    }

    if (normalizeEditorText(pre.editor) === cfg.exactText) {
      const canNativeUndo = typeof document.execCommand === 'function' &&
        document.activeElement === pre.editor &&
        hasCollapsedSelectionInsideEditor(pre.editor);
      if (canNativeUndo) {
        try {
          document.execCommand('undo', false);
        } catch (_) {
          // Check structural emptiness below.
        }

        if (isEditorStructurallyEmpty(pre.editor)) {
          const code = inserted ? ('post_insert_' + post.code) : 'native_insert_rejected';
          return fail(code, post.hardInvalidation, null, sameScope.timeOrigin, sameScope.articleCount);
        }
      }

      return fail('post_insert_undo_failed_manual_check', true, null, sameScope.timeOrigin, sameScope.articleCount);
    }

    // Arbitrary new content or partial residue: never overwrite; disarm and require manual check.
    return fail('post_insert_unknown_residue', true, null, sameScope.timeOrigin, sameScope.articleCount);
  }
})();
""";
    }

    private sealed record ScriptConfig(
        string Mode,
        string ExactText,
        string Origin,
        string Pathname,
        string Search,
        double? ExpectedTimeOrigin,
        string? ExpectedRoomMarker,
        string? AttemptId,
        string ComposerRootSelector,
        string ComposerBodySelector,
        string EditorSelector,
        string AttachmentsContainerSelector,
        string TrailingControlsSelector,
        string SubmitButtonSelector,
        string ArticleSelector,
        string MessageIdAttribute,
        string MessageIdMarkerToken);
}
