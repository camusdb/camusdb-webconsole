/**
 * The cell selection and the copy of the results grid (ResultsGrid.razor).
 *
 * The selection lives on the server, in the grid component. The table is virtualized, so the page
 * holds only the rows on the screen, and a copy can hold rows that the page never rendered. This
 * script turns mouse and key input into calls to the grid, and writes the text that the grid returns
 * to the clipboard.
 *
 * The listeners are on the document, so they work for each grid that a tab renders later. A grid
 * registers itself with its data-grid-id after its first render.
 *
 * A data tab can also change a cell in place. A double-click, or Enter or F2 on the selected cell,
 * asks the grid for an editor: an element with data-grid-editor. The grid keeps the edit on the
 * server. This script sends the editor's value when Enter, Tab or a click outside ends the edit.
 *
 * A drag of the handle in a header, an element with data-col-resize, changes the width of its column.
 * The script sets the widths during the drag, and sends them to the grid at the end of it.
 */
window.camusGrid = (function () {
  /** data-grid-id → DotNetObjectReference of the grid. */
  const grids = new Map();

  /** The grid and the last cell under the pointer while the left button is down on a cell. */
  let drag = null;

  /** The column resize while the pointer is down on a header handle. */
  let resize = null;

  /** True from the end of a resize until the click that the browser makes from it. */
  let resized = false;

  /** MinColumnWidth of ResultsGrid.razor. */
  const minColumnWidth = 40;

  function gridOf(element) {
    const wrap = element && element.closest ? element.closest(".results-grid-wrap[data-grid-id]") : null;
    if (!wrap) return null;
    const ref = grids.get(wrap.dataset.gridId);
    return ref ? { wrap, ref } : null;
  }

  function cellOf(element) {
    const td = element && element.closest ? element.closest("td[data-c]") : null;
    const tr = td ? td.closest("tr[data-r]") : null;
    if (!tr) return null;
    return { row: Number(tr.dataset.r), column: Number(td.dataset.c) };
  }

  function call(ref, method, ...args) {
    // A call that fails after the circuit closes has nothing to tell.
    ref.invokeMethodAsync(method, ...args).catch(() => {});
  }

  function errorText(error) {
    const text = error && error.message ? error.message : String(error || "");
    return text || null;
  }

  /** The old way: a hidden text area and execCommand. Pages that are not https or localhost have no navigator.clipboard. */
  function copyWithTextArea(text, wrap) {
    const area = document.createElement("textarea");
    area.value = text;
    area.setAttribute("readonly", "");
    area.style.position = "fixed";
    area.style.top = "0";
    area.style.left = "0";
    area.style.opacity = "0";
    document.body.appendChild(area);
    area.select();

    let copied = false;
    try {
      copied = document.execCommand("copy");
    } finally {
      document.body.removeChild(area);
      if (wrap) wrap.focus({ preventScroll: true });
    }

    if (!copied) throw new Error("the browser refused access to the clipboard.");
  }

  /**
   * Writes the text of a promise to the clipboard. Safari allows a clipboard write only inside the
   * click or the key press, and the text comes from the server after it. A ClipboardItem takes a
   * promise of the text, so the write starts inside the event and ends when the text comes.
   */
  async function writeClipboard(textPromise, wrap) {
    const clipboard = window.isSecureContext ? navigator.clipboard : null;

    if (clipboard && clipboard.write && typeof ClipboardItem === "function") {
      const blob = textPromise.then((text) => new Blob([text], { type: "text/plain" }));
      blob.catch(() => {});
      try {
        await clipboard.write([new ClipboardItem({ "text/plain": blob })]);
        return;
      } catch {
        // A browser without promises in ClipboardItem. The code below tries again.
      }
    }

    // This await gives the error of the server, when the grid could not make the text.
    const text = await textPromise;

    if (clipboard && clipboard.writeText) {
      try {
        await clipboard.writeText(text);
        return;
      } catch {
        // The code below tries the old way.
      }
    }

    copyWithTextArea(text, wrap);
  }

  function copy(ref, format, wrap) {
    const text = ref.invokeMethodAsync("GetCopyText", format);
    writeClipboard(text, wrap)
      .then(() => call(ref, "CopyFinished", format, true, null))
      .catch((error) => call(ref, "CopyFinished", format, false, errorText(error)));
  }

  /** The cell editor that holds the element, or null. */
  function editorOf(element) {
    return element && element.closest ? element.closest("[data-grid-editor]") : null;
  }

  function commitEdit(editor, move) {
    const ref = grids.get(editor.dataset.gridEditor);
    if (ref) call(ref, "CommitEdit", editor.value, move);
  }

  /** Enter saves, Tab saves and selects the next cell, and Escape ends the edit without a save. */
  function onEditorKey(e, editor) {
    if (e.isComposing) return;

    const plain = !e.ctrlKey && !e.metaKey && !e.altKey;
    if (e.key === "Enter" && plain && !e.shiftKey) {
      e.preventDefault();
      commitEdit(editor, "stay");
    } else if (e.key === "Tab" && plain) {
      e.preventDefault();
      commitEdit(editor, e.shiftKey ? "previous" : "next");
    } else if (e.key === "Escape") {
      e.preventDefault();
      const ref = grids.get(editor.dataset.gridEditor);
      if (ref) call(ref, "CancelEdit");
    }
  }

  function handleOf(element) {
    return element && element.closest ? element.closest("[data-col-resize]") : null;
  }

  function headerWidths(table) {
    return Array.from(table.tHead.rows[0].cells, (th) => Math.round(th.getBoundingClientRect().width));
  }

  /** Gives each column a fixed width. ResultsGrid.razor renders the same class and styles. */
  function applyWidths(table, widths) {
    const cols = table.querySelectorAll("colgroup > col");
    widths.forEach((width, i) => { cols[i].style.width = width + "px"; });
    table.style.width = widths.reduce((sum, width) => sum + width, 0) + "px";
    table.classList.add("results-table-sized");
  }

  /** The width that the column takes for its header and the cells on the screen, with no fixed widths. */
  function contentWidth(table, column) {
    const cols = Array.from(table.querySelectorAll("colgroup > col"));
    const before = { sized: table.classList.contains("results-table-sized"), style: table.style.cssText, cols: cols.map((c) => c.style.width) };

    table.classList.remove("results-table-sized");
    table.style.width = "max-content";
    table.style.minWidth = "0";
    cols.forEach((c) => { c.style.width = ""; });
    const width = Math.ceil(table.tHead.rows[0].cells[column].getBoundingClientRect().width);

    table.style.cssText = before.style;
    table.classList.toggle("results-table-sized", before.sized);
    cols.forEach((c, i) => { c.style.width = before.cols[i]; });
    return width;
  }

  document.addEventListener("pointerdown", (e) => {
    const handle = e.button === 0 && e.isPrimary ? handleOf(e.target) : null;
    const grid = handle ? gridOf(handle) : null;
    if (!grid) return;

    const table = handle.closest("table");
    resize = { ref: grid.ref, handle, table, column: Number(handle.dataset.colResize), startX: e.clientX, start: headerWidths(table), widths: null };
    // The handle gets the pointer until the button goes up, also outside the grid.
    handle.setPointerCapture(e.pointerId);
    handle.classList.add("dragging");
  });

  document.addEventListener("pointermove", (e) => {
    if (!resize || !e.isPrimary) return;
    const delta = Math.round(e.clientX - resize.startX);
    // A click or a double-click can move the pointer a little. It is not a drag.
    if (!resize.widths && Math.abs(delta) < 3) return;

    resize.widths = resize.start.slice();
    resize.widths[resize.column] = Math.max(minColumnWidth, resize.start[resize.column] + delta);
    applyWidths(resize.table, resize.widths);
  });

  function endResize(e) {
    if (!resize || !e.isPrimary) return;
    const { ref, handle, widths } = resize;
    resize = null;
    handle.classList.remove("dragging");
    if (!widths) return;

    resized = true;
    setTimeout(() => { resized = false; }, 0);
    call(ref, "SetColumnWidths", widths);
  }

  document.addEventListener("pointerup", endResize);
  document.addEventListener("pointercancel", endResize);

  // A click on the header sorts. The click of a resize must not, and it can land on the header itself.
  // In the capture phase of the window, so that it stops before Blazor sees it.
  window.addEventListener("click", (e) => {
    if (!resized && !(handleOf(e.target) && gridOf(e.target))) return;
    resized = false;
    e.stopPropagation();
  }, true);

  document.addEventListener("mousedown", (e) => {
    if (e.button !== 0) return;
    // A click in the editor puts the cursor in its text, as in each other input.
    if (editorOf(e.target)) return;
    const grid = gridOf(e.target);
    const cell = grid ? cellOf(e.target) : null;
    if (!cell) return;

    // The grid selects cells, not text. Without this, a Shift+click or a drag also selects text.
    e.preventDefault();
    const selection = window.getSelection();
    if (selection) selection.removeAllRanges();
    grid.wrap.focus({ preventScroll: true });

    drag = { ref: grid.ref, wrap: grid.wrap, row: cell.row, column: cell.column };
    call(grid.ref, "SelectCell", cell.row, cell.column, e.shiftKey);
  });

  document.addEventListener("mousemove", (e) => {
    if (!drag) return;
    if ((e.buttons & 1) === 0) {
      drag = null;
      return;
    }

    if (!drag.wrap.contains(e.target)) return;
    const cell = cellOf(e.target);
    if (!cell || (cell.row === drag.row && cell.column === drag.column)) return;

    drag.row = cell.row;
    drag.column = cell.column;
    call(drag.ref, "SelectCell", cell.row, cell.column, true);
  });

  document.addEventListener("mouseup", () => {
    drag = null;
  });

  document.addEventListener("contextmenu", (e) => {
    const grid = gridOf(e.target);
    const tr = grid ? e.target.closest("tr[data-r]") : null;
    if (!tr) return;

    e.preventDefault();
    const cell = cellOf(e.target);
    call(grid.ref, "OpenMenu", Number(tr.dataset.r), cell ? cell.column : -1,
      e.clientX, e.clientY, window.innerWidth, window.innerHeight);
  });

  document.addEventListener("dblclick", (e) => {
    if (editorOf(e.target)) return;
    const grid = gridOf(e.target);

    const handle = grid ? handleOf(e.target) : null;
    if (handle) {
      const table = handle.closest("table");
      const column = Number(handle.dataset.colResize);
      const widths = headerWidths(table);
      widths[column] = Math.max(minColumnWidth, contentWidth(table, column));
      applyWidths(table, widths);
      call(grid.ref, "SetColumnWidths", widths);
      return;
    }

    const cell = grid ? cellOf(e.target) : null;
    if (!cell) return;

    e.preventDefault();
    call(grid.ref, "BeginEdit", cell.row, cell.column);
  });

  // A click outside the editor ends the edit with a save. A focus that leaves the window does not: the
  // editor gets the focus again when the window does.
  document.addEventListener("focusout", (e) => {
    const editor = editorOf(e.target);
    if (!editor || !document.hasFocus()) return;
    commitEdit(editor, "blur");
  });

  // The boolean editor is a select. A new choice saves at once.
  document.addEventListener("change", (e) => {
    const editor = editorOf(e.target);
    if (editor && editor.tagName === "SELECT") commitEdit(editor, "stay");
  });

  document.addEventListener("keydown", (e) => {
    const editor = editorOf(e.target);
    if (editor) {
      onEditorKey(e, editor);
      return;
    }

    const grid = gridOf(e.target);
    if (!grid || e.target.matches("input, textarea, [contenteditable='true']")) return;

    const key = e.key.toLowerCase();
    const command = (e.ctrlKey || e.metaKey) && !e.altKey && !e.shiftKey;
    const plain = !e.ctrlKey && !e.metaKey && !e.altKey && !e.shiftKey;

    if (command && key === "c") {
      if (grid.wrap.dataset.hasSelection !== "true") return;
      e.preventDefault();
      copy(grid.ref, "text", grid.wrap);
    } else if (command && key === "a") {
      e.preventDefault();
      call(grid.ref, "SelectAll");
    } else if (e.key === "Escape") {
      call(grid.ref, "Escape");
    } else if ((e.key === "Enter" || e.key === "F2") && plain && e.target === grid.wrap) {
      // Only on the grid itself: Enter on a row action button presses the button.
      if (grid.wrap.dataset.hasSelection !== "true") return;
      e.preventDefault();
      call(grid.ref, "EditSelectedCell");
    }
  });

  // The copy items of the grid's menu. The menu is not inside the grid, so each item names its grid.
  document.addEventListener("click", (e) => {
    const item = e.target && e.target.closest ? e.target.closest("[data-grid-copy]") : null;
    if (!item) return;
    const ref = grids.get(item.dataset.gridId);
    if (!ref) return;

    const wrap = document.querySelector(`.results-grid-wrap[data-grid-id="${item.dataset.gridId}"]`);
    copy(ref, item.dataset.gridCopy, wrap);
  });

  return {
    /** json-editor.js copies with it too. */
    writeClipboard,

    register(id, ref) {
      grids.set(id, ref);
    },

    unregister(id) {
      grids.delete(id);
      if (drag && !document.contains(drag.wrap)) drag = null;
    },

    /** Puts the focus in the new cell editor, with its text selected, so that typing replaces it. */
    focusEditor(id) {
      const editor = document.querySelector(`[data-grid-editor="${id}"]`);
      if (!editor) return;
      editor.focus();
      if (typeof editor.select === "function") editor.select();
    },

    /**
     * Gives the focus back to the grid after an edit, so that the keys work on it again. Only when the
     * focus is in the grid or nowhere: a click on another element keeps its focus.
     */
    focusGrid(id) {
      const wrap = document.querySelector(`.results-grid-wrap[data-grid-id="${id}"]`);
      if (!wrap) return;
      const active = document.activeElement;
      if (active && active !== document.body && !wrap.contains(active)) return;
      wrap.focus({ preventScroll: true });
    },
  };
})();
