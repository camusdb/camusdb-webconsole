/**
 * The keys, the focus and the copy of the JSON dialog (EditJsonDialog.razor).
 *
 * The tree lives on the server, in the dialog component, and the page holds only the rows on the
 * screen. This script turns keys into calls to the dialog, and reads the text of the Code view.
 *
 * The listeners are on the document, so they work for each dialog that opens later. A dialog registers
 * itself with its data-json-dialog id after its first render.
 */
window.camusJson = (function () {
  /** data-json-dialog → DotNetObjectReference of the dialog. */
  const dialogs = new Map();

  const treeKeys = new Set([
    "ArrowDown", "ArrowUp", "ArrowLeft", "ArrowRight", "PageDown", "PageUp", "Home", "End", "Enter", "F2",
  ]);

  function rootOf(id) {
    return document.querySelector(`[data-json-dialog="${id}"]`);
  }

  /** The dialog that holds the element. The title and the buttons are not inside data-json-dialog. */
  function dialogOf(element) {
    const frame = element && element.closest ? element.closest(".mud-dialog") : null;
    const root = frame ? frame.querySelector("[data-json-dialog]") : null;
    return root ? dialogs.get(root.dataset.jsonDialog) || null : null;
  }

  function call(ref, method, ...args) {
    // A call that fails after the circuit closes has nothing to tell.
    ref.invokeMethodAsync(method, ...args).catch(() => {});
  }

  document.addEventListener("keydown", (e) => {
    if (e.isComposing) return;
    const ref = dialogOf(e.target);
    if (!ref) return;

    if (e.key === "Escape") {
      // Monaco stops the event when Escape closes its own widget, such as the search box.
      if (e.defaultPrevented) return;
      e.preventDefault();
      call(ref, "EscapePressed");
      return;
    }

    if (e.ctrlKey || e.metaKey || e.altKey || e.shiftKey) return;

    if (e.target.matches("[data-json-tree]") && treeKeys.has(e.key)) {
      // Without this, the arrow keys also scroll the tree.
      e.preventDefault();
      call(ref, "TreeKey", e.key);
    } else if (e.key === "Enter" && e.target.closest("[data-json-edit]")) {
      e.preventDefault();
      call(ref, "CommitValue", true);
    }
  });

  // A click outside the value editor keeps the value. A focus that leaves the window does not end the
  // edit: the editor gets the focus again when the window does.
  document.addEventListener("focusout", (e) => {
    const edit = e.target && e.target.closest ? e.target.closest("[data-json-edit]") : null;
    if (!edit || !document.hasFocus() || (e.relatedTarget && edit.contains(e.relatedTarget))) return;
    const ref = dialogOf(edit);
    if (ref) call(ref, "CommitValue", false);
  });

  document.addEventListener("click", (e) => {
    const button = e.target && e.target.closest ? e.target.closest("[data-json-copy]") : null;
    const ref = button ? dialogOf(button) : null;
    if (!ref) return;

    window.camusGrid.writeClipboard(ref.invokeMethodAsync("GetCopyText"), button)
      .then(() => call(ref, "CopyFinished", true))
      .catch(() => call(ref, "CopyFinished", false));
  });

  return {
    register(id, ref) {
      dialogs.set(id, ref);
    },

    /**
     * BlazorMonaco keeps each editor that it made, with its text, until the page closes. A document can be
     * large, so the dialog releases its editor.
     */
    unregister(id, editorId) {
      dialogs.delete(id);
      const editors = window.blazorMonaco.editors;
      const index = editors.findIndex((holder) => holder.id === editorId);
      if (index < 0) return;
      const [holder] = editors.splice(index, 1);
      const model = holder.editor.getModel();
      holder.editor.dispose();
      if (model) model.dispose();
    },

    focusTree(id) {
      const root = rootOf(id);
      const tree = root && root.querySelector("[data-json-tree]");
      if (tree) tree.focus({ preventScroll: true });
    },

    /** Puts the focus in the value editor, with its text selected, so that typing replaces it. */
    focusValue(id) {
      const root = rootOf(id);
      const editor = root && root.querySelector("[data-json-value]");
      if (!editor) return;
      editor.focus();
      if (typeof editor.select === "function") editor.select();
    },

    /** Scrolls the tree until the row is on the screen. The page can have no element for the row yet. */
    showRow(id, index, rowHeight) {
      const root = rootOf(id);
      const tree = root && root.querySelector("[data-json-tree]");
      if (!tree) return;
      const top = index * rowHeight;
      if (top < tree.scrollTop) tree.scrollTop = top;
      else if (top + rowHeight > tree.scrollTop + tree.clientHeight)
        tree.scrollTop = top + rowHeight - tree.clientHeight;
    },

    /**
     * The text of the Code view, which .NET reads as a stream. The line break at the end is not part of
     * the text. It makes the stream at least one byte long, because an empty stream never ends.
     */
    readText(editorId) {
      const text = window.blazorMonaco.editor.getEditor(editorId).getValue();
      return new TextEncoder().encode(text + "\n");
    },
  };
})();
