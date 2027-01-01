// @ts-check
/*
 * WebMCP page tools.
 *
 * Tools that work on the page the user sees: what the page is, what it shows, where its menus lead, opening another
 * page of the same site, reading and filling its fields, and outlining anything on it to show the user what an agent
 * means. They never leave the site, and filling in a form does not save it, so the user reviews the changes an agent
 * makes. What can take effect at once is a consequential tool, which waits for the user's approval: page_submit_form
 * presses a form's button, such as Save, and page_set_live_field sets a field outside a form, whose change the page may
 * apply by itself.
 *
 * What the tools answer is text of the page, which others may have written, so each tool that answers it is marked
 * `untrustedContentHint`: an agent reads it as data and not as instructions.
 *
 * The tools are registered with the standard `document.modelContext.registerTool`, so any WebMCP agent can use them:
 * the browser's own assistant, or the CrestApps AI chat. As WebMCP defines, each answers a JSON-serializable value and
 * reports a failure by rejecting. Load webmcp-polyfill.js first in browsers without native WebMCP.
 */

(function () {
  'use strict';

  var MAX_HEADINGS = 20;
  var MAX_LINKS = 200;
  var MAX_FIELDS = 200;
  var MAX_VALUE_LENGTH = 2000;
  var MAX_HINT_LENGTH = 500;
  var MAX_OPTIONS = 50;
  var MAX_CONTENT_LENGTH = 8000;
  var MAX_TABLES = 10;
  var MAX_TABLE_ROWS = 50;
  var MAX_CELL_LENGTH = 300;
  var MAX_FIELD_TEXT_LENGTH = 500;
  var MAX_ELEMENT_TEXT_LENGTH = 200;
  var MAX_FOUND_NAMES = 20;

  // How long the tools wait for a page they opened to take the place of this one.
  var LEAVING_MS = 1500;

  // How long the site may take to say whether a page exists. Nothing else runs while it is asked.
  var PAGE_CHECK_MS = 5000;

  // How long a picker may take to answer a search, how long all searches of a call may take, how long a picker may take to
  // show what was selected, how long all searches that put the old choices back may take, and how often the tools look. A
  // call that puts them back takes 40 + 5 + 5 + 5 seconds at most, because the chat waits 60 seconds for its answer.
  var SEARCH_MS = 10000;
  var CALL_MS = 40000;
  var SELECT_MS = 5000;
  var RESTORE_MS = 5000;
  var LOOK_MS = 50;

  // Marks what the tools outlined. It holds nothing: anything on the page, an AI answer included, can carry an attribute.
  var HIGHLIGHT_ATTRIBUTE = 'data-webmcp-highlight';

  // The outline each element had before the tools outlined it, which page_clear_highlights puts back.
  var ownOutlines = new WeakMap();

  // The outline those tools draw, as inline style properties, so the page needs no stylesheet.
  var HIGHLIGHT_OUTLINE = { outlineColor: '#dc3545', outlineStyle: 'solid', outlineWidth: '3px', outlineOffset: '2px' };

  // The selectors the tools read the page with.
  var selectors = {
    description: 'meta[name="description"]',
    headings: 'h1, h2',
    main: 'main, [role="main"]',
    // What page_read_content leaves out of the page's text: scripts, menus, hidden parts, the chat itself, and anything
    // a page marks with data-webmcp-ignore. A form is read, with what its fields hold: admin pages often wrap a whole
    // list in one, for bulk actions, and an editor's values are what the user sees.
    ignored: 'script, style, noscript, template, svg, nav, aside, datalist, dialog:not([open]), [hidden], [aria-hidden="true"], [role="navigation"], [data-webmcp-ignore], [class*="ai-chat-widget"]',
    links: 'nav a[href], header a[href], aside a[href], [role="navigation"] a[href]',
    // The links in what the page shows, such as the one that edits a record: pages, not files or places on this page.
    contentLinks: 'a[href]:not([href^="#"]):not([download])',
    // A link the page's script handles, to ask first or to post: opening its address would skip that.
    actionLink: '[onclick], [data-confirm], [data-method], [data-url-af], [data-bs-toggle="modal"]',
    // What holds one record of a list, so the "Edit" of one can be told from the next.
    record: 'tr, li, article, .card',
    // A menu of actions on a record, whose items are no records themselves.
    actionMenu: '[role="menu"], .dropdown-menu',
    fields: 'input, select, textarea',
    // A code editor. The box it types into is part of the editor, and no field of the page.
    codeEditor: '.CodeMirror, .monaco-editor',
    // The box that searches the choices of a bootstrap-select list, which is part of the list and no field of the page.
    searchBox: '.bs-searchbox input',
    // What names, by its id, the hidden input a list keeps its value in: the list itself, or the element around it.
    valuesHolder: '[data-values-input]',
    // What a page shows in place of a text box it hides: an editor the tools do not know how to fill in. Known editors
    // only: a preview in an iframe, or a note the user can edit, next to a hidden text box is not its editor.
    editor: '.cm-editor, .CodeMirror, .monaco-editor, .trumbowyg-box, .tox-tinymce, .mce-tinymce, .ck-editor, .cke, .ql-container, .ProseMirror, .note-editor, .jodit-container, .fr-box, .toastui-editor-defaultUI, [data-lexical-editor], trix-editor',
    // The chat itself, and what a page keeps from the tools: its fields are not listed and nothing in it is outlined.
    excluded: '[data-webmcp-ignore], [class*="ai-chat-widget"]',
    highlighted: '[' + HIGHLIGHT_ATTRIBUTE + ']',
    // The help text a page shows for a field, a check box's own wrapper, and the parts of a page that hold many fields,
    // where looking for what belongs to one field stops.
    hint: '.form-text, .hint',
    check: 'input[type="checkbox"], input[type="radio"]',
    checkWrapper: '.form-check',
    section: 'body, main, form, fieldset, table, .card, .tab-pane, [role="tabpanel"]',
    // Help shown only on hover, in a field's label; a tab panel; and the message Bootstrap shows under an invalid field.
    tooltip: '[title], [data-bs-title], [data-bs-original-title]',
    tabPanel: '[role="tabpanel"], .tab-pane',
    invalidFeedback: '.invalid-feedback',
    // The message a page shows next to a field only while it refuses the value: Blazor's ValidationMessage, or text in
    // Bootstrap's danger color. A red link or button is an action, not a message.
    fieldMessage: '.validation-message, .text-danger:not(a):not(button):not(.btn)',
    // What page_highlight_element never searches by its text, and what it outlines in place of the text it found.
    unsearched: 'script, style, noscript, template, datalist, option, optgroup, .ai-chat-message-item',
    control: 'a, button, summary, [role="button"], [role="tab"], [role="menuitem"]',
    button: 'button, .btn, [role="button"]',
    title: 'h1, h2, h3, h4, h5, h6, .card-header',
    // What submits a form when it is pressed; a <button> in a form does unless it has another type.
    submit: 'button, input[type="submit"], input[type="image"]',
  };

  // Field types an agent never reads or fills.
  var SKIPPED_TYPES = ['hidden', 'password', 'file', 'submit', 'button', 'reset', 'image'];
  var SKIPPED_NAMES = ['__RequestVerificationToken'];

  // Field types the user changes although the page marks them read-only: a browser ignores both attributes on them.
  var ALWAYS_EDITABLE_TYPES = ['checkbox', 'radio', 'select', 'range', 'color'];

  // Inputs that are no field to a person.
  var UNSEEN_TYPES = ['hidden', 'submit', 'button', 'reset', 'image'];

  var FIELD_VALUE_DESCRIPTION = 'The value. For a check box, true or false. For a list, a choice\'s value or text. For a searchable field, the whole name of a choice as the page shows it, which the tool searches for; a list of names when it takes several (multiple), with those to keep, because the field then holds exactly these; or an empty text to take the choice away.';

  // The limits page_list_form_fields reports, by the attribute that sets each.
  var FIELD_LIMITS = { min: 'min', max: 'max', step: 'step', minLength: 'minlength', maxLength: 'maxlength', pattern: 'pattern' };

  function cleanText(value) {
    return (value == null ? '' : String(value)).replace(/\s+/g, ' ').trim();
  }


  // An address that starts with a scheme, such as "https:" or "javascript:".
  var ABSOLUTE_ADDRESS = /^[A-Za-z][A-Za-z0-9+.-]*:/;

  /**
   * A field whose choices load while the user types in its search box, such as the content picker of Orchard Core, and how
   * to work it. A choice has the value the form saves and the text the user reads.
   *
   * @typedef {{ value: string, text: string }} PickerChoice
   * @typedef {object} Picker
   * @property {string} field A selector of the field: the element the page's label is for.
   * @property {string} container A selector of the element around the field that the user sees as the picker, with its search box.
   * @property {string} searchBox A selector of the box the user types in, inside the container.
   * @property {(field: any) => PickerChoice[] | null} choices What the picker found for the text in its search box, or null
   *   while it still searches.
   * @property {(field: any) => PickerChoice[]} selected What is selected.
   * @property {(field: any, choice: PickerChoice) => void} select Selects a choice the picker found, as the user would. The
   *   picker may have searched for something else, or lost another choice, since it found this one.
   * @property {(field: any, choice: PickerChoice) => void} remove Takes a selected choice away, as the user would.
   * @property {(field: any) => boolean} [isMultiple] Whether several choices can be selected. One by default.
   * @property {(field: any) => any} [valuesInput] The hidden input the form saves the value from. By default the one that the
   *   field, or the element around it, names in data-values-input.
   */

  /** @type {Picker[]} */
  var pickers = [];

  // What stopSubmits() was asked for and is not released yet, the last one at the end.
  /** @type {{ hasTried: boolean, form: any }[]} */
  var submitStops = [];

  // What a page hears when the user acts: a press of a button, a key such as Ctrl+S, or another choice in a list.
  var USER_EVENTS = ['click', 'keydown', 'keypress', 'change'];

  // Ends when the last call that sets a picker does.
  var lastPick = Promise.resolve();

  // The tools register() registered, by ModelContext and name, so the CrestApps chat can run them through their own
  // execute and tell the model why one failed (executeTool reports every failure as "Tool execution failed").
  var registeredTools = new WeakMap();

  // Elements that start a new line in the text page_read_content reads.
  var BLOCK_TAGS = ['ADDRESS', 'ARTICLE', 'BLOCKQUOTE', 'BR', 'DD', 'DETAILS', 'DIV', 'DL', 'DT', 'FIELDSET', 'FIGCAPTION', 'FIGURE', 'FOOTER', 'H1', 'H2', 'H3', 'H4', 'H5', 'H6', 'HEADER', 'HR', 'LI', 'OL', 'P', 'PRE', 'SECTION', 'SUMMARY', 'UL'];

  function isIgnored(node) {
    if (node.hidden || (typeof node.matches === 'function' && node.matches(selectors.ignored))) {
      return true;
    }

    // Parts the page hides with CSS, such as closed menus and modals.
    return typeof node.checkVisibility === 'function' && !node.checkVisibility();
  }

  var FIELD_TAGS = ['INPUT', 'SELECT', 'TEXTAREA'];

  /**
   * The text page_read_content shows for a form field, where the page shows it: its value, the chosen option of a
   * list, or [x] / [ ] for a check box. Fields an agent never reads (hidden, password, file, buttons, disabled, the
   * antiforgery token) and empty fields show nothing.
   */
  function fieldText(field) {
    // A picker shows what is selected itself. Its list may hold what a search found.
    if (!isListed(field) || fieldPicker(field)) {
      return '';
    }

    var type = fieldType(field);

    if (type === 'checkbox' || type === 'radio') {
      return field.checked ? '[x]' : '[ ]';
    }

    var text = type === 'select'
      ? Array.prototype.filter.call(field.options || [], function (option) { return option.selected; })
        .map(function (option) { return cleanText(option.text); })
        .join(', ')
      : cleanText(field.value);

    return text.length > MAX_FIELD_TEXT_LENGTH ? text.slice(0, MAX_FIELD_TEXT_LENGTH) + '…' : text;
  }

  function shortText(value) {
    var text = cleanText(value);

    return text.length > MAX_CELL_LENGTH ? text.slice(0, MAX_CELL_LENGTH) + '…' : text;
  }

  function cellText(cell) {
    return shortText(cell.textContent);
  }

  function readTable(table) {
    var rows = Array.prototype.slice.call(table.rows || []);
    var headers = [];

    if (rows.length && Array.prototype.every.call(rows[0].cells || [], function (cell) { return (cell.tagName || '').toUpperCase() === 'TH'; })) {
      headers = Array.prototype.map.call(rows.shift().cells, cellText);
    }

    var caption = table.caption ? cleanText(table.caption.textContent) : '';

    return {
      caption: caption || null,
      headers: headers,
      rows: rows.slice(0, MAX_TABLE_ROWS).map(function (row) {
        return Array.prototype.map.call(row.cells || [], cellText);
      }),
      totalRows: rows.length,
    };
  }

  /**
   * Reads the text and the tables of the page's main region, the way a person reads it: menus, forms, hidden parts
   * and the chat are left out, and each table is read once, as rows, where the text says [table N].
   */
  function readContent(doc) {
    var root = doc.querySelector(selectors.main) || doc.body;
    var lines = [];
    var line = [];
    var tables = [];
    var tableCount = 0;

    function endLine() {
      var text = cleanText(line.join(' '));

      if (text) {
        lines.push(text);
      }

      line = [];
    }

    function walk(node) {
      if (node.nodeType === 3) {
        line.push(node.nodeValue);

        return;
      }

      if (node.nodeType !== 1 || isIgnored(node)) {
        return;
      }

      var tag = (node.tagName || '').toUpperCase();

      if (FIELD_TAGS.indexOf(tag) >= 0) {
        line.push(fieldText(node));

        return;
      }

      if (tag === 'TABLE') {
        endLine();
        tableCount++;

        if (tables.length < MAX_TABLES) {
          tables.push(readTable(node));
          lines.push('[table ' + tables.length + ']');
        }

        return;
      }

      var isBlock = BLOCK_TAGS.indexOf(tag) >= 0;

      if (isBlock) {
        endLine();
      }

      var children = node.childNodes || [];

      for (var i = 0; i < children.length; i++) {
        walk(children[i]);
      }

      if (isBlock) {
        endLine();
      }
    }

    if (root) {
      walk(root);
      endLine();
    }

    var text = lines.join('\n');
    var truncated = text.length > MAX_CONTENT_LENGTH || tableCount > tables.length ||
      tables.some(function (table) { return table.totalRows > table.rows.length; });

    return {
      text: text.length > MAX_CONTENT_LENGTH ? text.slice(0, MAX_CONTENT_LENGTH) + '…' : text,
      tables: tables,
      truncated: truncated,
    };
  }

  function resolveSameOrigin(href, loc) {
    if (!href) {
      return null;
    }

    try {
      var url = new URL(href, loc.href);

      return url.origin === loc.origin ? url : null;
    } catch (error) {
      return null;
    }
  }

  // Whether an address is the page the user has open, whatever place on it.
  function isCurrentPage(loc, address) {
    var page = resolveSameOrigin(cleanText(address), loc);
    var current = new URL(loc.href);

    return !!page && page.pathname === current.pathname && page.search === current.search;
  }

  // Throws when the user opened another page before allowing a call: what it would change there is not what they allowed.
  function requireCurrentPage(loc, address) {
    if (!isCurrentPage(loc, address)) {
      var current = new URL(loc.href);

      throw new Error('The user is on "' + current.pathname + current.search + '" now, not on "' + cleanText(address) + '", so nothing was changed. Open the page you mean first.');
    }
  }

  // The text of a link, or the name of one that shows only an icon.
  function linkText(link) {
    return cleanText(link.textContent) || cleanText(link.getAttribute('aria-label')) || cleanText(link.getAttribute('title'));
  }

  // The first text an element shows, and the link it is in, if any.
  function firstText(element) {
    var texts = element.ownerDocument.createTreeWalker(element, 4);

    while (texts.nextNode()) {
      var text = cleanText(texts.currentNode.nodeValue);

      if (text) {
        return { text: text, link: texts.currentNode.parentElement.closest('a') };
      }
    }

    return null;
  }

  /**
   * The name of the record a link is in: the first cell of its row that has a text, or the title of its card or list item,
   * else the text that starts it. Empty when that is the link itself, or the link is in no record. A row counts before a
   * list inside it, and an item that names nothing but the link, as in a menu of actions, leaves it to the record around.
   */
  function recordName(link) {
    var row = link.closest('tr');

    if (row) {
      var cell = Array.prototype.find.call(row.cells, function (candidate) { return cleanText(candidate.textContent); });

      return cell && !cell.contains(link) ? cellText(cell) : '';
    }

    for (var record = link.closest(selectors.record); record; record = record.parentElement && record.parentElement.closest(selectors.record)) {
      var title = record.querySelector(selectors.title);
      var first = title ? null : firstText(record);

      if (title && !title.contains(link)) {
        return cellText(title);
      }

      if (first && !(first.link && first.link.contains(link))) {
        return first.link ? cellText(first.link) : first.text.slice(0, MAX_CELL_LENGTH);
      }

      // The link is the name of this record, unless it is one of the actions in a menu.
      if (!record.parentElement || !record.parentElement.matches(selectors.actionMenu)) {
        return '';
      }
    }

    return '';
  }

  // The links that stay on this site, each address once: those in what the page shows first, then the menus in its main
  // region, such as a pager, then the other menus, so a large menu never takes the place of a record in a cut list.
  // Those the page's script handles are left out.
  function listLinks(doc, loc) {
    var skipped = selectors.ignored + ', ' + selectors.unsearched;
    var main = doc.querySelector(selectors.main);
    var root = main || doc.body;
    var menuNames = new Map();
    var seen = new Set();
    var links = [];

    function add(link, record) {
      var url = resolveSameOrigin(link.getAttribute('href'), loc);
      var text = linkText(link);

      if (url && text && !seen.has(url.href)) {
        // A menu names the page an address opens, where the page itself may only say "Cancel" or "Back".
        var menuName = menuNames.get(url.href);

        seen.add(url.href);
        links.push(record && !menuName ? { text: text, record: record, url: url.href } : { text: menuName || text, url: url.href });
      }
    }

    var menuLinks = Array.prototype.filter.call(doc.querySelectorAll(selectors.links), function (link) {
      return link.matches(selectors.contentLinks) && !link.matches(selectors.actionLink) && !link.closest(selectors.excluded);
    });

    menuLinks.forEach(function (link) {
      var url = resolveSameOrigin(link.getAttribute('href'), loc);

      if (url && !menuNames.get(url.href)) {
        menuNames.set(url.href, linkText(link));
      }
    });

    Array.prototype.forEach.call(root ? root.querySelectorAll(selectors.contentLinks) : [], function (link) {
      if (!link.matches(selectors.links) && !link.matches(selectors.actionLink) && !link.closest(skipped)) {
        add(link, recordName(link));
      }
    });

    menuLinks.forEach(function (link) {
      if (main && main.contains(link)) {
        add(link, '');
      }
    });

    menuLinks.forEach(function (link) {
      add(link, '');
    });

    return links;
  }

  function fieldType(field) {
    var tag = (field.tagName || '').toLowerCase();

    if (tag === 'select' || tag === 'textarea') {
      return tag;
    }

    return (field.type || 'text').toLowerCase();
  }

  // The box a code editor types into, or the one that searches the choices of a list: part of a field, and none itself.
  function isInnerInput(field) {
    if (typeof field.closest !== 'function') {
      return false;
    }

    return (fieldType(field) === 'textarea' && !!field.closest(selectors.codeEditor)) || field.matches(selectors.searchBox) ||
      pickers.some(function (picker) {
        return field.matches(picker.searchBox) && !field.matches(picker.field) && !!field.closest(picker.container);
      });
  }

  /**
   * Teaches the tools a picker of the page, so an agent can select a value in it and the user sees its name on the card
   * they allow. Added while the page loads: the tools remember what a field held before the user's first click.
   *
   * @param {Picker} picker How to work it.
   */
  function addPicker(picker) {
    ['field', 'container', 'searchBox', 'choices', 'selected', 'select', 'remove'].forEach(function (member) {
      if (!picker[member]) {
        throw new TypeError('The picker has no "' + member + '".');
      }
    });

    // The browser throws for a selector it cannot read, which would otherwise stop every tool.
    [picker.field, picker.container, picker.searchBox].forEach(function (selector) {
      if (window.document) {
        window.document.createElement('div').matches(selector);
      }
    });

    pickers.push(guardPicker(picker));
  }

  /**
   * A picker that says which field it is when the page's script fails to answer, such as for one that is not ready yet, or
   * answers something the tools cannot use.
   *
   * @param {Picker} picker What the page added.
   * @returns {Picker}
   */
  function guardPicker(picker) {
    function isList(answer) {
      // Without a value, every choice would pass for the same one, and the card would miss a change.
      return Array.isArray(answer) && answer.every(function (choice) {
        return !!choice && typeof choice.value === 'string' && (typeof choice.text === 'string' || choice.text === null);
      });
    }

    function ask(member, isUsable) {
      return function (field) {
        try {
          var answer = picker[member](field);

          if (!isUsable(answer)) {
            throw new TypeError('"' + member + '" answered something the tools cannot use.');
          }

          // The page's own list would change with the picker.
          return Array.isArray(answer) ? answer.slice() : answer;
        } catch (error) {
          console.warn('The "' + member + '" of the picker "' + picker.field + '" failed.', error);

          throw new Error('The page\'s script for the field "' + (fieldLabel(field) || fieldKey(field)) + '" failed, so the tools cannot read or set it. Tell the user, and outline it with page_highlight_field so they select the value.', { cause: error });
        }
      };
    }

    return {
      field: picker.field,
      container: picker.container,
      searchBox: picker.searchBox,
      choices: ask('choices', function (answer) { return answer == null || isList(answer); }),
      selected: ask('selected', isList),
      select: function (field, choice) { picker.select(field, choice); },
      remove: function (field, choice) { picker.remove(field, choice); },
      isMultiple: picker.isMultiple && ask('isMultiple', function () { return true; }),
      valuesInput: picker.valuesInput && ask('valuesInput', function (answer) { return !answer || typeof answer.value === 'string'; }),
    };
  }

  function fieldPicker(field) {
    return (typeof field.closest === 'function' && pickers.find(function (picker) {
      return field.matches(picker.field) && field.closest(picker.container);
    })) || null;
  }

  function takesSeveral(field, picker) {
    return !!picker.isMultiple && !!picker.isMultiple(field);
  }

  // The names of what is selected in a picker, as page_set_form_field takes them.
  function pickedValue(field, picker) {
    var names = picker.selected(field).map(function (choice) { return cleanText(choice.text); });

    return takesSeveral(field, picker) ? names : names[0] || '';
  }

  /**
   * The hidden input the form saves in place of a list, such as a picker's: the one its host names, else the one that the
   * list, or the element around it, names in data-values-input. Null when the form saves the field itself.
   */
  function valuesInput(field, picker) {
    if (picker && picker.valuesInput) {
      return picker.valuesInput(field);
    }

    var holder = typeof field.closest === 'function' ? field.closest(selectors.valuesHolder) : null;
    var input = holder ? field.ownerDocument.getElementById(holder.getAttribute('data-values-input')) : null;

    // Another form does not save it with the list, and around several fields it is the input of the first one that is no
    // check box, such as one that narrows the search.
    return input && input.type === 'hidden' && input.form === field.form && (holder === field || seenFields(holder).find(function (seen) {
      return !seen.matches(selectors.check);
    }) === field) ? input : null;
  }

  // The fields a person sees in an element, also the ones the tools never read, such as a password.
  function seenFields(element) {
    return Array.prototype.filter.call(element.querySelectorAll(selectors.fields), function (field) {
      return UNSEEN_TYPES.indexOf(fieldType(field)) < 0 && !isInnerInput(field);
    });
  }

  /**
   * The closest element around a field that has something a selector matches and no other field, so a label, a hint or a
   * message in it belongs to that field, whatever classes the page lays its forms out with. Null when there is none.
   */
  function ownWrapper(field, selector) {
    var wrapper = field.parentElement;

    while (wrapper && !wrapper.matches(selectors.section) && seenFields(wrapper).length === 1) {
      if (wrapper.querySelector(selector)) {
        return wrapper;
      }

      wrapper = wrapper.parentElement;
    }

    return null;
  }

  /**
   * The label right next to a field: before it, or after a check box or radio button, which is where most pages put
   * theirs. A label between a check box and another field is the check box's, unless that has one before it.
   */
  function labelBeside(field) {
    var before = field.previousElementSibling;

    if (before && before.matches('label')) {
      var check = before.previousElementSibling;

      if (!check || !check.matches(selectors.check) || labelBeside(check) !== before) {
        return before;
      }
    }

    var after = field.nextElementSibling;

    return after && after.matches('label') && field.matches(selectors.check) ? after : null;
  }

  /**
   * The label of a field: the one the page links to it, else the one right next to it or in its own wrapper, which a page
   * often leaves unlinked (a label whose "for" names another id, or none). Null when the field has none.
   */
  function labelElement(field) {
    if (field.labels && field.labels.length > 0 && cleanText(field.labels[0].textContent)) {
      return field.labels[0];
    }

    // The page named the field itself, so a label near it may be another field's.
    if (cleanText(field.getAttribute('aria-label'))) {
      return null;
    }

    var beside = labelBeside(field);
    var wrapper = beside ? null : ownWrapper(field, 'label');
    var label = wrapper ? wrapper.querySelector('label') : beside;

    return label && !label.control && cleanText(label.textContent) ? label : null;
  }

  function fieldLabel(field) {
    var label = labelElement(field);

    return (label && cleanText(label.textContent)) || cleanText(field.getAttribute('aria-label')) || cleanText(field.getAttribute('placeholder'));
  }

  // Whether the page asks for a value: the field says so, or its label has the star people read as "required".
  function isRequired(field) {
    var label = labelElement(field);

    return !!field.required || field.getAttribute('aria-required') === 'true' || (!!label && /\*(\s|$)/.test(cleanText(label.textContent)));
  }

  // Whether the page shows a value the user cannot type over. A script still could, and the page would show a value nobody
  // could have typed and the site does not expect.
  function isReadOnly(field) {
    return ALWAYS_EDITABLE_TYPES.indexOf(fieldType(field)) < 0 && (!!field.readOnly || field.getAttribute('aria-readonly') === 'true');
  }

  function requireEditable(field) {
    if (isReadOnly(field)) {
      throw refusal('readOnly', 'The field "' + (fieldLabel(field) || fieldKey(field)) + '" is read-only, so nothing was set: the page does not let the user type in it either. Tell the user, or outline it with page_highlight_field when the page has another way to change it, such as a date to pick.');
    }
  }

  function isListed(field) {
    return !field.disabled && isReadable(field);
  }

  // Whether the tools may tell what a field holds.
  function isReadable(field) {
    return SKIPPED_TYPES.indexOf(fieldType(field)) < 0 &&
      SKIPPED_NAMES.indexOf(field.name) < 0 && !isInnerInput(field) &&
      !(typeof field.closest === 'function' && field.closest(selectors.excluded));
  }

  /**
   * The editor a page shows in place of a text box, such as a Markdown or rich text editor. The user sees the editor, and it
   * puts its own text into the box when the form is submitted, so a value the tools put only into the box is lost.
   *
   * @returns {{ element: Element, read?: () => string, write?: (value: string) => void } | null} What the user sees, and how to
   *   read and write its text; without write, the tools cannot fill it in. Null for a text box without an editor.
   */
  function fieldEditor(field) {
    var doc = field.ownerDocument;
    var view = doc && doc.defaultView;

    if (!view || fieldType(field) !== 'textarea' || typeof field.closest !== 'function') {
      return null;
    }

    // Trumbowyg is a jQuery plugin. It keeps the box up to date while the user types, but not the other way around.
    var rich = view.jQuery && view.jQuery.fn && view.jQuery.fn.trumbowyg ? view.jQuery(field) : null;

    if (rich && rich.data('trumbowyg')) {
      return {
        element: field.closest('.trumbowyg-box') || field,
        read: function () { return field.value; },
        write: function (value) { rich.trumbowyg('html', value); },
      };
    }

    // CodeMirror 5, which EasyMDE and SimpleMDE are built on. It puts itself right after its box, and knows which one it is.
    var mirror = Array.prototype.find.call(field.parentElement ? field.parentElement.querySelectorAll('.CodeMirror') : [], function (element) {
      return element.CodeMirror && element.CodeMirror.getTextArea && element.CodeMirror.getTextArea() === field;
    });

    if (mirror) {
      return {
        element: mirror.closest('.EasyMDEContainer') || mirror,
        read: function () { return mirror.CodeMirror.getValue(); },
        write: function (value) {
          mirror.CodeMirror.setValue(value);
          mirror.CodeMirror.save();
        },
      };
    }

    // Any other editor, such as Monaco, is next to its box: in the closest element around the box that has one and no other
    // field. A text box the user sees, next to something else that can be edited, has no editor.
    var wrapper = ownWrapper(field, selectors.editor);
    var unknown = wrapper && isHidden(field, wrapper) ? Array.prototype.find.call(wrapper.querySelectorAll(selectors.editor), function (element) {
      return !isHidden(element, wrapper);
    }) : null;

    return unknown ? { element: unknown } : null;
  }

  // What the user sees of a field: its picker or its editor, when it has one. Finding the editor reads the elements around
  // the field, so these take the one fieldEditor found instead of looking for it again.
  function shownField(field, editor) {
    var picker = fieldPicker(field);

    return picker ? field.closest(picker.container) : editor ? editor.element : field;
  }

  function fieldValue(field, editor) {
    return editor && editor.read ? editor.read() : field.value;
  }

  function writeValue(field, editor, value) {
    if (editor) {
      editor.write(value);
    } else {
      field.value = value;
    }
  }

  function listFields(doc) {
    return Array.prototype.filter.call(doc.querySelectorAll(selectors.fields), isListed);
  }

  // Whether a field is in no form, so nothing is submitted and the page may apply a change to it at once.
  function isOutsideForm(field) {
    return !!field.ownerDocument && !field.form;
  }

  function hintText(elements) {
    return cleanText(Array.prototype.map.call(elements, function (element) {
      return element.textContent;
    }).join(' ')).substring(0, MAX_HINT_LENGTH);
  }

  // The text of what a wrapper shows. Pages often render a message up front and hide it until it applies.
  function shownText(wrapper, selector) {
    return hintText(Array.prototype.filter.call(wrapper.querySelectorAll(selector), function (element) {
      return !isHidden(element, wrapper);
    }));
  }

  /**
   * The help text the page shows for a field: the elements the field names in aria-describedby; else, for a check box,
   * the help text in its .form-check or right after it; else the help text in the closest element that holds no other
   * field, so a hint never attaches to the wrong field. Empty when the field has none.
   */
  function fieldHint(field) {
    var doc = field.ownerDocument;
    var describedBy = cleanText(field.getAttribute('aria-describedby'));

    if (doc && describedBy) {
      var described = hintText(describedBy.split(' ').map(function (id) {
        return doc.getElementById(id);
      }).filter(Boolean));

      if (described) {
        return described;
      }
    }

    if (typeof field.closest !== 'function') {
      return '';
    }

    var check = field.closest(selectors.checkWrapper);

    if (check) {
      var checkHint = shownText(check, selectors.hint);

      if (checkHint) {
        return checkHint;
      }

      // Bootstrap puts a check box's help text after its .form-check, so one wrapper can hold several check boxes.
      if (check.nextElementSibling && check.nextElementSibling.matches(selectors.hint) && !isHidden(check.nextElementSibling, check.parentElement)) {
        return hintText([check.nextElementSibling]);
      }
    }

    var wrapper = ownWrapper(field, selectors.hint);

    return wrapper ? shownText(wrapper, selectors.hint) : '';
  }

  // Help the page shows only on hover: the tooltips in the field's label, and the field's own title.
  function fieldTooltip(field) {
    var label = labelElement(field);
    var elements = label && typeof label.querySelectorAll === 'function' ? Array.prototype.slice.call(label.querySelectorAll(selectors.tooltip)) : [];

    elements.push(field);

    return cleanText(elements.map(function (element) {
      return element.getAttribute('data-bs-original-title') || element.getAttribute('data-bs-title') || element.getAttribute('title');
    }).filter(Boolean).join(' '));
  }

  // The name of the tab that opens a panel. Empty when the page does not say which one does.
  function tabName(panel) {
    var doc = panel.ownerDocument;
    var labelledBy = cleanText(panel.getAttribute('aria-labelledby')).split(' ')[0];
    var id = panel.id ? CSS.escape(panel.id) : '';
    var tab = (labelledBy && doc.getElementById(labelledBy)) ||
      (id && doc.querySelector('[aria-controls="' + id + '"], [data-bs-target="#' + id + '"], [href="#' + id + '"]'));

    return tab ? cleanText(tab.textContent) : '';
  }

  // The name of the tab an element is on, so an agent can tell the user which tab to open: "Processing > Tasks" for a
  // tab inside another. Empty when it is on no tab.
  function elementTab(element) {
    var panel = element.ownerDocument ? element.closest(selectors.tabPanel) : null;
    var names = [];

    while (panel) {
      names.unshift(tabName(panel));
      panel = panel.parentElement ? panel.parentElement.closest(selectors.tabPanel) : null;
    }

    return names.filter(Boolean).join(' > ');
  }

  // Whether the page hides an element for another reason than a closed tab, which elementTab names: usually a choice on
  // the form that does not need it, or a closed section. With "within", only what hides it inside that element counts.
  function isHidden(element, within) {
    var view = element.ownerDocument && element.ownerDocument.defaultView;

    for (var node = view ? element : null; node && node !== within; node = node.parentElement) {
      if (view.getComputedStyle(node).display === 'none' && !(node.matches(selectors.tabPanel) && tabName(node))) {
        return true;
      }

      // A closed <details> shows only its summary.
      if (node.tagName !== 'SUMMARY' && node.parentElement && node.parentElement.matches('details:not([open])')) {
        return true;
      }
    }

    return false;
  }

  /**
   * Why the page refuses a field's value: the browser's own check (except an empty required field, which required
   * already says), else the message the page shows for the field: ASP.NET's or Blazor's validation message, a text in
   * Bootstrap's danger color in the field's own wrapper, or its .invalid-feedback next to a field marked invalid. Empty
   * when the page refuses nothing.
   */
  function fieldError(field) {
    if (field.validity && !field.validity.valid && !field.validity.valueMissing) {
      return cleanText(field.validationMessage);
    }

    var doc = field.ownerDocument;

    if (!doc || typeof field.closest !== 'function') {
      return '';
    }

    var message = field.name ? doc.querySelector('[data-valmsg-for="' + CSS.escape(field.name) + '"]') : null;
    var ownMessages = ownWrapper(field, selectors.fieldMessage);
    var text = (message && cleanText(message.textContent)) || (ownMessages && hintText(Array.prototype.filter.call(ownMessages.querySelectorAll(selectors.fieldMessage), function (element) {
      // The red star of a required field is no message, nor is one the page keeps hidden until it applies.
      return !element.closest('label') && cleanText(element.textContent) !== '*' && !isHidden(element, ownMessages);
    }))) || '';

    if (text || !field.matches('.is-invalid, [aria-invalid="true"]')) {
      return text;
    }

    var wrapper = ownWrapper(field, selectors.invalidFeedback) || field.parentElement;
    var feedback = wrapper ? wrapper.querySelector(selectors.invalidFeedback) : null;

    return feedback ? cleanText(feedback.textContent) : '';
  }

  // Outlines an element in red. An element outlined again keeps the outline it had before the first time.
  function outline(element) {
    if (!ownOutlines.has(element)) {
      var ownOutline = {};

      Object.keys(HIGHLIGHT_OUTLINE).forEach(function (property) {
        ownOutline[property] = element.style[property];
      });

      ownOutlines.set(element, ownOutline);
    }

    element.setAttribute(HIGHLIGHT_ATTRIBUTE, '');
    Object.assign(element.style, HIGHLIGHT_OUTLINE);

    // A scrolling table cuts off what is drawn around its rows, so a row's outline goes inside it.
    if (element.tagName === 'TR') {
      element.style.outlineOffset = '-' + HIGHLIGHT_OUTLINE.outlineWidth;
    }
  }

  function isVisible(element) {
    return typeof element.checkVisibility !== 'function' || element.checkVisibility();
  }

  // Outlines an element, brings it into view, and answers whether the user can see it.
  function show(element) {
    outline(element);
    element.scrollIntoView({ block: 'center', behavior: 'smooth' });

    return isVisible(element);
  }

  /**
   * What the tools call each of the page's fields, different for each: its name; its id when other fields share the name, as
   * the boxes of one group do; else the name with the field's place among them. A disabled field keeps its place, so a key
   * means the same field after the page disables another.
   */
  function fieldKeys(fields) {
    var doc = fields.length ? fields[0].ownerDocument : null;
    var places = new Map();
    var counts = new Map();
    var keys = new Map();

    Array.prototype.forEach.call(doc ? doc.querySelectorAll(selectors.fields) : fields, function (field) {
      if (UNSEEN_TYPES.indexOf(fieldType(field)) < 0) {
        counts.set(field.name, (counts.get(field.name) || 0) + 1);
        places.set(field, counts.get(field.name));
      }
    });

    fields.forEach(function (field) {
      if (!field.name || counts.get(field.name) === 1) {
        keys.set(field, field.name || field.id || fieldLabel(field));
      } else {
        keys.set(field, field.id && doc && doc.getElementById(field.id) === field ? field.id : field.name + '#' + places.get(field));
      }
    });

    return keys;
  }

  function fieldKey(field) {
    return fieldKeys(field.ownerDocument ? listFields(field.ownerDocument) : [field]).get(field);
  }

  function describeField(field, keys) {
    var type = fieldType(field);
    var editor = fieldEditor(field);
    var picker = fieldPicker(field);
    var value = fieldValue(field, editor);
    var picked = null;

    try {
      picked = picker && { value: pickedValue(field, picker), isMultiple: takesSeveral(field, picker) };
    } catch (error) {
      // Only this field cannot be read. The picker said why in the console.
    }

    var description = {
      key: keys ? keys.get(field) : fieldKey(field),
      name: field.name,
      id: field.id,
      label: fieldLabel(field),
      type: type,
      value: picker ? picked && picked.value : type === 'checkbox' || type === 'radio'
        ? !!field.checked
        : String(value == null ? '' : value).substring(0, MAX_VALUE_LENGTH),
      required: isRequired(field),
    };

    Object.keys(FIELD_LIMITS).forEach(function (limit) {
      var limitValue = field.getAttribute(FIELD_LIMITS[limit]);

      if (limitValue) {
        description[limit] = limitValue;
      }
    });

    var hint = cleanText(fieldHint(field) + ' ' + fieldTooltip(field)).substring(0, MAX_HINT_LENGTH);

    if (hint) {
      description.hint = hint;
    }

    var error = fieldError(field);

    if (error) {
      description.error = error;
    }

    var tab = elementTab(field);

    if (tab) {
      description.tab = tab;
    }

    if (isHidden(shownField(field, editor))) {
      description.hidden = true;
    }

    if (isReadOnly(field)) {
      description.readOnly = true;
    }

    if (isOutsideForm(field)) {
      description.outsideForm = true;
    }

    if (picker ? picked && picked.isMultiple : type === 'select' && field.multiple) {
      description.multiple = true;
    }

    if (picker && !picked) {
      description.unreadable = true;
    }

    if (picker) {
      description.searchable = true;
    } else if (type === 'select') {
      var allOptions = field.options || [];

      // A long list, such as every voice of a speech service, is cut to its first choices and the chosen ones.
      description.options = Array.prototype.filter.call(allOptions, function (option, index) {
        return index < MAX_OPTIONS || option.selected;
      }).map(function (option) {
        return { value: option.value, text: cleanText(option.text), selected: !!option.selected };
      });

      if (allOptions.length > description.options.length) {
        description.optionCount = allOptions.length;
      }
    }

    return description;
  }

  // A label as a person says it: without the star of a required field.
  function spokenLabel(label) {
    return label.replace(/\s*\*$/, '').toLowerCase();
  }

  // The fields a key, name, id or label means: one, unless the page gives several visible fields the same.
  function findFields(doc, key) {
    var wanted = cleanText(key).toLowerCase();

    if (!wanted) {
      return [];
    }

    var fields = listFields(doc);
    var keys = fieldKeys(fields);
    var matchers = [
      function (field) {
        return keys.get(field).toLowerCase() === wanted;
      },
      function (field) {
        return (field.name || '').toLowerCase() === wanted;
      },
      function (field) {
        return (field.id || '').toLowerCase() === wanted;
      },
      function (field) {
        return !!spokenLabel(wanted) && spokenLabel(fieldLabel(field)) === spokenLabel(wanted);
      },
    ];

    for (var m = 0; m < matchers.length; m++) {
      var found = fields.filter(matchers[m]);

      // A form that shows other fields for another choice can have two fields of one name: the user means the one shown.
      if (found.length) {
        var shown = found.filter(function (field) {
          return !isHidden(shownField(field, null));
        });

        return shown.length ? shown : found;
      }
    }

    return [];
  }

  function requireField(doc, key) {
    var found = findFields(doc, key);

    if (!found.length) {
      throw new Error('No editable field on the page is named "' + cleanText(key) + '".');
    }

    // Taking the first of a group would tick the wrong box without anyone noticing.
    if (found.length > 1) {
      var keys = fieldKeys(listFields(doc));

      throw new Error('More than one field is called "' + cleanText(key) + '". Use the key of the one you mean: ' + found.slice(0, MAX_OPTIONS).map(function (field) {
        return '"' + keys.get(field) + '" (' + fieldLabel(field) + ')';
      }).join(', ') + '.');
    }

    return found[0];
  }

  // What a person may call an element: the text it shows, its name for screen readers, its tooltip or its picture's text.
  function elementNames(element) {
    var isField = FIELD_TAGS.indexOf((element.tagName || '').toUpperCase()) >= 0;

    return [
      isField ? '' : element.textContent,
      // An input button shows its value; a <button> shows its content and keeps its value to itself.
      isField && /^(button|submit|reset)$/.test(element.type) ? element.value : '',
      element.getAttribute('aria-label'),
      element.getAttribute('data-bs-original-title') || element.getAttribute('data-bs-title') || element.getAttribute('title'),
      element.getAttribute('alt'),
    ].map(function (name) {
      return cleanText(name).toLowerCase();
    }).filter(Boolean);
  }

  /**
   * What to outline for an element that shows a text: a field itself, the field of a label, the button or link around an
   * icon or a word, the row of a table cell, the card of its title, else the element itself.
   */
  function highlightTarget(doc, element) {
    if (FIELD_TAGS.indexOf(element.tagName) >= 0) {
      return element;
    }

    var label = element.closest('label');
    var field = label && listFields(doc).find(function (candidate) {
      return labelElement(candidate) === label;
    });

    if (field) {
      return field;
    }

    var control = element.closest(selectors.control);
    var cell = element.closest('td');

    // A link in a cell names the record of its row. A button is an action the user looks for.
    if (control && (!cell || control.matches(selectors.button))) {
      return control;
    }

    if (cell) {
      return cell.parentElement;
    }

    var title = element.closest(selectors.title);
    var card = title ? title.closest('.card') : null;

    return card && card.querySelector(selectors.title).contains(element) ? card : element;
  }

  // How many levels above an element a text shows, so the closest element to it wins. Infinity when it shows nowhere.
  function distanceTo(element, text) {
    var distance = 0;

    for (var node = element; node; node = node.parentElement) {
      if (cleanText(node.textContent).toLowerCase().indexOf(text) >= 0) {
        return distance;
      }

      distance++;
    }

    return Infinity;
  }

  // Keeps the elements with the lowest score.
  function lowest(elements, score) {
    var scores = elements.map(score);
    var best = Math.min.apply(null, scores);

    return elements.filter(function (element, index) {
      return scores[index] === best;
    });
  }

  /**
   * Finds what page_highlight_element outlines: the elements with exactly that text, else the field with that label,
   * else the smallest elements that contain the text. Of several, the ones closest to the "near" text are kept, then the
   * ones the user can see, then the ones in the page's main area rather than its menus.
   */
  function findElements(doc, text, near) {
    var wanted = cleanText(text).toLowerCase();
    var nearText = cleanText(near).toLowerCase();

    if (!wanted) {
      return [];
    }

    var skipped = selectors.unsearched + ', ' + selectors.excluded;
    // Not the elements around a text that only the chat, a script or a list's choices show.
    var searched = Array.prototype.filter.call(doc.body.querySelectorAll('*'), function (element) {
      return elementNames(element).some(function (name) {
        return name.indexOf(wanted) >= 0;
      }) && !element.closest(skipped) && !Array.prototype.some.call(element.querySelectorAll(skipped), function (inner) {
        return cleanText(inner.textContent).toLowerCase().indexOf(wanted) >= 0;
      });
    });
    var found = searched.filter(function (element) {
      return elementNames(element).indexOf(wanted) >= 0;
    });

    if (!found.length) {
      var field = findFields(doc, text)[0];

      found = field ? [field] : lowest(searched, function (element) {
        return Math.min.apply(null, elementNames(element).filter(function (name) {
          return name.indexOf(wanted) >= 0;
        }).map(function (name) {
          return name.length;
        }));
      });
    }

    // The innermost element of those that show the same text.
    found = found.filter(function (element) {
      return !found.some(function (other) {
        return other !== element && element.contains(other);
      });
    });

    if (nearText) {
      found = lowest(found.filter(function (element) {
        return distanceTo(element, nearText) < Infinity;
      }), function (element) {
        return distanceTo(element, nearText);
      });
    }

    found = lowest(found, function (element) {
      return isVisible(element) ? 0 : 1;
    });
    found = lowest(found, function (element) {
      return element.closest(selectors.main) ? 0 : 1;
    });
    // A button "Search" rather than the label "Search" of the box next to it, which page_highlight_field outlines.
    found = lowest(found, function (element) {
      return element.closest('label') ? 1 : 0;
    });

    return Array.from(new Set(found.map(function (element) {
      return highlightTarget(doc, element);
    })));
  }

  // The text of an element without what the page keeps from the tools.
  function readableText(element) {
    var copy = element.cloneNode(true);

    Array.prototype.forEach.call(copy.querySelectorAll(selectors.unsearched + ', ' + selectors.excluded), function (inner) {
      inner.remove();
    });

    return cleanText(copy.textContent);
  }

  // Remembers what a field holds, with the rest of its group for a radio button, and answers how to put it back. That answers
  // the field the page must hear from then: for a radio button, the one that is chosen again.
  function rememberField(field) {
    var type = fieldType(field);

    if (type === 'select') {
      var chosen = Array.prototype.map.call(field.options || [], function (option) { return option.selected; });

      return function () {
        Array.prototype.forEach.call(field.options || [], function (option, index) { option.selected = chosen[index]; });

        return field;
      };
    }

    if (type === 'checkbox' || type === 'radio') {
      var group = type === 'radio' && field.form && field.name ? Array.prototype.filter.call(field.form.elements, function (other) {
        return other.type === 'radio' && other.name === field.name;
      }) : [field];
      var checked = group.map(function (other) { return other.checked; });

      return function () {
        group.forEach(function (other, index) { other.checked = checked[index]; });

        return group[checked.indexOf(true)] || field;
      };
    }

    var editor = fieldEditor(field);
    var value = fieldValue(field, editor);

    return function () {
      writeValue(field, editor, value);

      return field;
    };
  }

  /**
   * Keeps the page from submitting any form until release(), and says whether it tried to. Some pages submit a form as soon
   * as a field changes, such as a filter. What a page saves in another way cannot be seen here. The user can still submit one,
   * with a click, a key or a change of their own. onlyFor() lets every other form go too: a page that takes a while to
   * answer may submit one for another reason.
   */
  function stopSubmits(doc) {
    var view = doc && doc.defaultView;
    var forms = view && view.HTMLFormElement && view.HTMLFormElement.prototype;
    var submit = forms && forms.submit;
    /** @type {{ hasTried: boolean, form: any }} */
    var own = { hasTried: false, form: null };
    var isUserActing = false;
    // The form whose button the user pressed. The page may check it first, and submit it a moment later.
    var userForm = null;

    function noticeUser(event) {
      // The browser also marks the change of a check box as the user's own when a script presses the box. The user's comes
      // with a click or a key of theirs, except in the list a browser opens for a select.
      if (event.isTrusted && (event.type !== 'change' || event.target.tagName === 'SELECT')) {
        var button = event.type === 'click' ? event.target.closest(selectors.submit) : null;

        userForm = (button && /^(submit|image)$/.test(button.type) && button.form) || userForm;
        isUserActing = true;
        setTimeout(function () { isUserActing = false; });
      }
    }

    function stops(other, form) {
      return !other.form || other.form === form;
    }

    // Whether the page submits that form because of a change, and not the user. Notes it for the change that was made last,
    // the one the page answers.
    function isAnswer(form) {
      // A page can keep the submit() below and call it after release().
      if (isUserActing || (!!form && form === userForm) || submitStops.indexOf(own) < 0 || !stops(own, form)) {
        return false;
      }

      submitStops.filter(function (other) { return stops(other, form); }).pop().hasTried = true;

      return true;
    }

    function stop(event) {
      if (isAnswer(event.target)) {
        event.preventDefault();
        event.stopImmediatePropagation();
      }
    }

    submitStops.push(own);

    if (forms) {
      USER_EVENTS.forEach(function (type) { view.addEventListener(type, noticeUser, true); });
      view.addEventListener('submit', stop, true);
      // submit() raises no event, and a page can call it on any form.
      forms.submit = function () {
        if (!isAnswer(this)) {
          submit.call(this);
        }
      };
    }

    return {
      hasTried: function () { return own.hasTried; },
      onlyFor: function (form) { own.form = form; },
      release: function () {
        submitStops.splice(submitStops.indexOf(own), 1);

        if (forms) {
          USER_EVENTS.forEach(function (type) { view.removeEventListener(type, noticeUser, true); });
          view.removeEventListener('submit', stop, true);
          forms.submit = submit;
        }
      },
    };
  }

  /**
   * Changes a field and tells the page, without letting it submit a form in answer, and says whether it tried to.
   *
   * @param {any} field The field.
   * @param {() => any} apply Changes the field, and answers the one the page must hear from. An editor tells the page itself
   *   as soon as its text changes.
   */
  function changeWithoutSubmit(field, apply) {
    var submits = stopSubmits(field.ownerDocument);

    try {
      var changed = apply();

      raise(changed, 'input');
      raise(changed, 'change');
    } finally {
      submits.release();
    }

    return submits.hasTried();
  }

  function isTrue(value) {
    return value === true || String(value).toLowerCase() === 'true';
  }

  // The choice of a list with that value or text.
  function findOption(field, value) {
    var wanted = cleanText(value).toLowerCase();

    return Array.prototype.find.call(field.options || [], function (candidate) {
      return String(candidate.value).toLowerCase() === wanted || cleanText(candidate.text).toLowerCase() === wanted;
    });
  }

  // An error that also tells the approval card why the call would change nothing.
  function refusal(problem, message) {
    return Object.assign(new Error(message), { problem: problem });
  }

  function requireFillable(field, editor) {
    if (editor && !editor.write) {
      throw refusal('cannotFill', 'The field "' + (fieldLabel(field) || fieldKey(field)) + '" has an editor of its own, which cannot be filled in for the user. Outline it with page_highlight_field, and give the user the text to put in it.');
    }
  }

  // Whether two texts are the same but for their line endings, which an editor such as CodeMirror makes its own.
  function isSameText(text, other) {
    return String(text).replace(/\r\n?/g, '\n') === String(other).replace(/\r\n?/g, '\n');
  }

  function pause() {
    return new Promise(function (resolve) { setTimeout(resolve, LOOK_MS); });
  }

  // Looks until there is something else than null, and answers null when there is nothing in time.
  async function waitFor(look, milliseconds) {
    var end = Date.now() + milliseconds;
    var found = look();

    while (found === null && Date.now() < end) {
      await pause();
      found = look();
    }

    return found;
  }

  function isNamed(choice, name) {
    return cleanText(choice.text).toLowerCase() === name.toLowerCase();
  }

  function isAmong(choice, choices) {
    return choices.some(function (other) { return other.value === choice.value; });
  }

  // The names of the choices a value means, for a picker: one, several, or none for an empty value.
  function choiceNames(value) {
    return (Array.isArray(value) ? value : [value]).map(cleanText).filter(Boolean);
  }

  // An agent that leaves the value out did not ask to take every choice away.
  function requireChoice(value, label) {
    if (value == null || (Array.isArray(value) && value.some(function (name) { return name == null; }))) {
      throw new Error('The call gives no value for the field "' + label + '", so nothing was set. Give the name of a choice, or an empty text to take the choice away.');
    }
  }

  // While a picker searches or shows a choice, the page may take the field away, or keep it for another record the user
  // opens. Once the picker was changed, nobody can say any more that nothing was set.
  function requirePresent(field, label, call, isChanged) {
    var isSamePage = call.isSamePage();

    if (isSamePage && field.isConnected && !field.disabled) {
      return;
    }

    if (isChanged) {
      throw new Error((isSamePage ? 'The page took the field "' + label + '" away' : 'The user opened another page') + ' while "' + label + '" was being set, so its value may have changed. Tell the user to check it.');
    }

    throw new Error(isSamePage
      ? 'The page took the field "' + label + '" away, so nothing was set. Read the fields again.'
      : 'The user opened another page meanwhile, so nothing was set. Read that page first.');
  }

  /**
   * Searches a picker for a name, as the user would, and answers what it found. The search box holds afterwards what it held
   * before. Typing changes nothing the user allowed, so a page that would submit the form because of it is stopped.
   */
  async function searchPicker(field, picker, label, name, call) {
    function typeText(text) {
      var box = field.closest(picker.container).querySelector(picker.searchBox);

      if (!box) {
        return null;
      }

      var typed = box.value;
      var submits = stopSubmits(field.ownerDocument);

      try {
        box.value = text;
        raise(box, 'input');
      } finally {
        submits.release();
      }

      return typed;
    }

    var before = typeText(name);

    try {
      var choices = before === null ? null : await waitFor(function () {
        call.requireRunning();
        requirePresent(field, label, call);

        return picker.choices(field) || null;
      }, call.searchMs);

      if (!choices) {
        throw new Error('The field "' + label + '" did not answer the search for "' + name + '", so nothing was set. Tell the user, and outline it with page_highlight_field so they select the value.');
      }

      return choices;
    } finally {
      if (before !== null && field.isConnected) {
        typeText(before);
      }
    }
  }

  // The one choice of a picker with a name. Throws, with what the search found, when there is none or more than one: the
  // agent would guess, and the user allows the name they read.
  async function findChoice(field, picker, label, name, call) {
    var choices = await searchPicker(field, picker, label, name, call);
    var found = choices.filter(function (choice) { return isNamed(choice, name); });

    if (found.length === 1) {
      return found[0];
    }

    if (found.length) {
      throw new Error('The field "' + label + '" has ' + found.length + ' choices called "' + name + '", so nothing was set. Tell the user, and outline it with page_highlight_field so they select the one they mean.');
    }

    var others = Array.from(new Set(choices.map(function (choice) { return shortText(choice.text); })));

    throw new Error('The field "' + label + '" has no choice called "' + name + '", so nothing was set. ' + (others.length
      ? 'The search found: "' + others.slice(0, MAX_FOUND_NAMES).join('", "') + '"' + (others.length > MAX_FOUND_NAMES ? ' and ' + (others.length - MAX_FOUND_NAMES) + ' more' : '') + '. Tell the user, and ask which one they mean.'
      : 'The search found nothing. Tell the user.'));
  }

  /**
   * Makes a picker hold the choices with some names, and no others, as setField does for another field. It searches for
   * every name before it changes anything, so a name that is not found leaves the picker as it was.
   *
   * @param {any} field The field.
   * @param {Picker} picker Its picker.
   * @param {string} label What the user calls the field.
   * @param {any} value The name, or the names, of the choices. Empty to take every choice away.
   * @param {PageCall} call The call that sets it.
   */
  async function setPicker(field, picker, label, value, call) {
    var names = choiceNames(value);
    var found = [];

    requirePresent(field, label, call);

    if (names.length > 1 && !takesSeveral(field, picker)) {
      throw new Error('The field "' + label + '" takes one choice, so nothing was set.');
    }

    function isWanted(choice) {
      return names.some(function (name) { return isNamed(choice, name); });
    }

    for (var i = 0; i < names.length; i++) {
      if (!picker.selected(field).concat(found).some(function (choice) { return isNamed(choice, names[i]); })) {
        found.push(await findChoice(field, picker, label, names[i], call));
      }
    }

    // The page and the picker may have changed during the search.
    call.requireRunning();
    call.requireAsShown();
    requirePresent(field, label, call);

    var doc = field.ownerDocument;
    var focused = doc.activeElement;
    var previousValue = pickedValue(field, picker);
    var before = picker.selected(field);
    var wanted = before.filter(isWanted);

    wanted = wanted.concat(found.filter(function (choice) { return !isAmong(choice, wanted); }));

    // A picker may take the focus from the box the user types their next message in. Where the user went since, they stay.
    function giveFocusBack() {
      var current = doc.activeElement;

      if (focused && focused !== doc.body && focused.isConnected && current !== focused &&
        (!current || current === doc.body || field.closest(picker.container).contains(current))) {
        focused.focus({ preventScroll: true });
      }
    }

    /**
     * Takes away what a picker should not keep, selects the choices it should hold and does not, and answers whether it then
     * holds them and whether the page tried to submit a form because of it. Some pickers show what was selected, tell the
     * page or take the focus a moment later.
     */
    async function hold(choices, kept, isHeld) {
      var form = field.form;
      var submits = call.isAllowed ? null : stopSubmits(doc);
      var held = null;

      try {
        picker.selected(field).forEach(function (choice) {
          if (!isAmong(choice, kept)) {
            picker.remove(field, choice);
          }
        });
        choices.forEach(function (choice) {
          if (!isAmong(choice, picker.selected(field))) {
            picker.select(field, choice);
          }
        });

        await pause();

        if (submits) {
          submits.onlyFor(form);
        }

        giveFocusBack();
        held = await waitFor(function () { return isHeld(picker.selected(field)) || null; }, SELECT_MS);
        giveFocusBack();
      } catch (error) {
        console.warn('The picker of the field "' + label + '" failed.', error);
      } finally {
        if (submits) {
          submits.release();
        }
      }

      return { isHeld: !!held, hasSubmitted: !!submits && submits.hasTried() };
    }

    // Selects the old choices again, in their order, also when the user stopped the answer. Answers whether the picker
    // holds them.
    async function putBack() {
      requirePresent(field, label, call, true);

      var restoring = Object.assign({}, call, { requireRunning: function () { } });
      var end = Date.now() + Math.min(call.searchMs, RESTORE_MS);
      var current;
      var same = 0;

      try {
        current = picker.selected(field);
      } catch (error) {
        return false;
      }

      function isSame(choice, index) {
        return !!choice && !!before[index] && choice.value === before[index].value;
      }

      while (isSame(current[same], same)) {
        same++;
      }

      for (var j = same; j < before.length; j++) {
        restoring.searchMs = end - Date.now();

        // A picker may only know the choices it found. Without time for it, the picker may still take the choice.
        if (restoring.searchMs > 0) {
          await searchPicker(field, picker, label, cleanText(before[j].text), restoring).catch(function () { });
        }
      }

      requirePresent(field, label, call, true);

      return (await hold(before, before.slice(0, same), function (held) { return held.length === before.length && held.every(isSame); })).isHeld;
    }

    var result = await hold(wanted, wanted, function (held) {
      return held.length === wanted.length && held.every(function (choice) { return isAmong(choice, wanted); });
    });

    if (result.hasSubmitted) {
      throw new Error('The page submits this form as soon as "' + label + '" changes, ' + (await putBack() ? 'so the value was put back' : 'and what it held before may be lost: tell the user to check it') + '. Use page_set_live_field, which asks the user first.');
    }

    if (!result.isHeld) {
      throw new Error('The field "' + label + '" did not take the value, and what it held before ' + (await putBack() ? 'was put back' : 'may be lost') + '. Outline it with page_highlight_field, and tell the user to select it.');
    }

    // A picker can hold a choice after its field is gone. A change the user allowed may itself open another address, as a
    // filter does.
    if (!field.isConnected || (!call.isAllowed && !call.isSamePage())) {
      requirePresent(field, label, call, true);
    }

    outline(shownField(field, null));

    return { field: describeField(field), previousValue: previousValue };
  }

  /**
   * Puts a value into a field as the user would, outlines it, and answers what it holds now and held before. Takes the
   * value back and throws when the page would submit the form because of it, unless the user allowed the change. Throws
   * too when the field is read-only or its editor does not take the text, so nothing is reported that the page would not
   * save.
   *
   * @typedef {{ isAllowed: boolean, searchMs: number, requireRunning: () => void, isSamePage: () => boolean, requireAsShown: () => void }} PageCall
   *   Whether the user allowed the change, how long a picker may search, what throws, before anything changes, when the
   *   call should do nothing any more, whether the user is still on the page of the call, and what throws when the user was
   *   shown something else.
   *
   * @param {any} field The field.
   * @param {any} value The value.
   * @param {PageCall} call The call that sets it.
   */
  function setField(field, value, call) {
    requireEditable(field);

    var name = fieldLabel(field) || fieldKey(field);
    var picker = fieldPicker(field);

    if (picker) {
      requireChoice(value, name);

      // One at a time: two calls would type in the same search box.
      var pick = lastPick.then(function () { return setPicker(field, picker, name, value, call); });

      lastPick = pick.then(function () { }, function () { });

      return pick;
    }

    call.requireAsShown();

    var type = fieldType(field);
    var editor = fieldEditor(field);

    requireFillable(field, editor);

    var before = fieldValue(field, editor);
    var previousValue = describeField(field).value;
    var putBack = rememberField(field);
    var option = type === 'select' ? findOption(field, value) : null;
    var text = value == null ? '' : String(value);

    if (type === 'select' && !option) {
      throw new Error('The list "' + fieldLabel(field) + '" has no choice "' + cleanText(value) + '".');
    }

    function apply() {
      if (type === 'checkbox' || type === 'radio') {
        field.checked = isTrue(value);
      } else if (option) {
        field.value = option.value;
      } else {
        writeValue(field, editor, text);
      }

      return field;
    }

    if (call.isAllowed) {
      raise(apply(), 'input');
      raise(field, 'change');
    } else if (changeWithoutSubmit(field, apply)) {
      changeWithoutSubmit(field, putBack);

      throw new Error('The page submits this form as soon as "' + name + '" changes, so the value was put back. Use page_set_live_field, which asks the user first.');
    }

    // An editor may tidy up the text it gets, such as its HTML, but one that kept the old text did not take it.
    if (editor && !isSameText(text, before) && isSameText(fieldValue(field, editor), before)) {
      throw new Error('The editor of "' + name + '" did not take the text. Outline it with page_highlight_field, and give the user the text to put in it.');
    }

    outline(shownField(field, editor));

    return { field: describeField(field), previousValue: previousValue };
  }

  /**
   * The button page_submit_form presses: the one with exactly that text, so the user allows the button they read. Only
   * a form the user can fill in counts: one without fields, such as the one behind a Delete button in a list, is an
   * action and not a form to save. Throws, with what the page has, when there is none or more than one form has it.
   */
  function requireSubmitButton(doc, text, near) {
    var wanted = cleanText(text).toLowerCase();
    var nearText = cleanText(near).toLowerCase();
    var fields = listFields(doc);
    var buttons = Array.prototype.filter.call(doc.querySelectorAll(selectors.submit), function (button) {
      return button.form && /^(submit|image)$/.test(button.type) && !button.disabled && isVisible(button) &&
        !button.closest(selectors.excluded) && fields.some(function (field) { return field.form === button.form; });
    });
    var found = buttons.filter(function (button) {
      return elementNames(button).indexOf(wanted) >= 0;
    });

    if (!found.length) {
      var names = Array.from(new Set(buttons.map(buttonText))).filter(Boolean);

      throw new Error('No form on the page has a button "' + cleanText(text) + '".' + (names.length ? ' The forms have: "' + names.join('", "') + '".' : ''));
    }

    if (nearText) {
      found = lowest(found, function (button) {
        return distanceTo(button, nearText);
      });

      if (distanceTo(found[0], nearText) === Infinity) {
        throw new Error('The page does not show "' + cleanText(near) + '", so it is not clear which "' + cleanText(text) + '" is meant.');
      }
    }

    // Two buttons do the same when their form receives the same from them, such as a Save above and below it.
    if (found.some(function (button) { return submission(button) !== submission(found[0]) || button.form !== found[0].form; })) {
      throw new Error('More than one button on the page says "' + cleanText(text) + '". Give near, a text close to the one you mean, such as the title of its form or the name of its record.');
    }

    return found[0];
  }

  // What a form receives from the button that submits it.
  function submission(button) {
    return JSON.stringify(['name', 'value', 'formaction', 'formmethod', 'form'].map(function (attribute) {
      return button.getAttribute(attribute);
    }));
  }

  function buttonText(button) {
    return cleanText(button.textContent) || cleanText(button.value) || cleanText(button.getAttribute('aria-label') || button.getAttribute('title'));
  }

  // The state of a field that holds choices.
  function choicesState(choices) {
    return {
      value: JSON.stringify(choices.map(function (choice) { return choice.value; })),
      shown: choices.map(function (choice) { return cleanText(choice.text); }).join(', '),
      detail: choices.map(function (choice) { return choice.value; }).join(', '),
    };
  }

  // Whether a hidden input saves exactly these values, in any order, as "1,2", "1;2" or a JSON list.
  function isSavedAs(saved, values) {
    function sorted(text) {
      return text.split(/[[\]"\s,;|]+/).filter(Boolean).sort().join();
    }

    return sorted(saved) === sorted(values);
  }

  // What a field holds: a value to compare, and what it shows for a person to read. A field the page fails to answer for
  // stops neither the tools nor the card, which says that it could not be read.
  function fieldState(field) {
    try {
      return readState(field);
    } catch (error) {
      return { value: null, shown: null, isUnreadable: true };
    }
  }

  function readState(field) {
    var type = fieldType(field);

    if (type === 'checkbox' || type === 'radio') {
      return { value: field.checked, shown: field.checked };
    }

    var picker = fieldPicker(field);
    var saved = valuesInput(field, picker);
    var text = picker || type === 'select' ? '' : fieldValue(field, fieldEditor(field));
    var state;

    try {
      state = picker
        ? choicesState(picker.selected(field))
        : type === 'select'
          ? choicesState(Array.prototype.filter.call(field.options, function (option) { return option.selected; }))
          : { value: text, shown: text };
    } catch (error) {
      if (!saved) {
        throw error;
      }

      // The card can still show what the form saves.
      state = choicesState([]);
    }

    if (!saved) {
      return state;
    }

    // Saved as a list, no value is "[]".
    var savedValue = saved.value === '[]' ? '' : saved.value;

    var shown = state.shown;

    if (type === 'select' && !picker && !isSavedAs(savedValue, state.detail)) {
      // A browser selects the first choice a search finds, whatever is saved.
      shown = '';
    } else if (type !== 'select' && !picker && shown && shown !== savedValue) {
      // What was typed in a text box need not be the name of what is saved.
      shown = savedValue ? shown + ' (' + savedValue + ')' : field.name ? shown : '';
    }

    // The form saves the hidden input, and the field too when it has a name. Without a name to show, the card shows what is
    // saved, such as an ID, rather than nothing.
    return { value: field.name ? JSON.stringify([state.value, savedValue]) : savedValue, shown: shown || savedValue, detail: savedValue };
  }

  // What each field held before the user or an agent changed it. The page's own defaults cannot tell: some libraries
  // never set them, and others change them with the value.
  var originals = new WeakMap();

  function rememberOriginals(doc) {
    Array.prototype.forEach.call(doc.querySelectorAll(selectors.fields), function (field) {
      if (!originals.has(field) && field.ownerDocument) {
        originals.set(field, fieldState(field));
      }
    });
  }

  /**
   * A label that says which field is meant, for a person: with its row, group or card when other fields of the form have the
   * same label, as the "Yes" of two questions.
   */
  function fullLabel(field, others) {
    function plain(candidate) {
      return fieldLabel(candidate).replace(/\s*\*$/, '');
    }

    var label = plain(field) || field.name || field.id;
    var isShared = others.some(function (other) { return other !== field && plain(other) === plain(field); });
    var group = isShared && !field.closest('tr') ? field.closest('fieldset, [role="group"], [role="radiogroup"]') : null;
    var legend = group && (group.querySelector('legend') || field.ownerDocument.getElementById(group.getAttribute('aria-labelledby') || ''));
    var context = isShared ? (legend && cleanText(legend.textContent)) || (group && cleanText(group.getAttribute('aria-label'))) || recordName(field) : '';

    return context ? context + ': ' + label : isShared && field.name && field.name !== label ? label + ' (' + field.name + ')' : label;
  }

  function change(field, before, after, others) {
    // What the tools never read, such as a password, stays hidden: only that it changed.
    var isSecret = !isReadable(field);

    function show(state, other) {
      return state.isUnreadable ? null : isSecret ? state.shown && '•••' : state.shown === other.shown && state.detail ? state.shown + ' (' + state.detail + ')' : state.shown;
    }

    return { label: fullLabel(field, others), before: show(before, after), after: show(after, before) };
  }

  // Whether a form saves what a field holds. It does not save a disabled field, but it does save the hidden input of a
  // disabled list, unless that is disabled too.
  function isSaved(field) {
    try {
      var saved = field.disabled ? valuesInput(field, fieldPicker(field)) : field;

      return !!saved && !saved.disabled;
    } catch (error) {
      // Nobody can tell, so the card names the field.
      return true;
    }
  }

  // The fields of a form a person fills in that changed, whoever changed them, without the one given. One that could not be
  // read, now or before, may have changed.
  function changedFields(form, except) {
    var fields = Array.prototype.filter.call(form.elements, function (field) {
      return FIELD_TAGS.indexOf(field.tagName) >= 0 && UNSEEN_TYPES.indexOf(fieldType(field)) < 0 && !isInnerInput(field) && isSaved(field);
    });
    var changes = [];

    fields.forEach(function (field) {
      var before = originals.get(field);
      var after = before && field !== except ? fieldState(field) : null;

      if (after && (before.isUnreadable || after.isUnreadable || before.value !== after.value)) {
        changes.push(change(field, before, after, fields));
      }
    });

    return changes;
  }

  // Where a form goes when that button, if any, submits it, such as "POST /Admin/Bots/Edit/1". Empty when it names no
  // address: the page itself, or its script, takes it.
  function submitAddress(doc, loc, form, button) {
    var action = button && button.hasAttribute('formaction') ? button.getAttribute('formaction') : form.getAttribute('action');
    var method = (button && button.getAttribute('formmethod')) || form.getAttribute('method') || '';

    if (!cleanText(action)) {
      return '';
    }

    try {
      var url = new URL(action, doc.baseURI);

      action = url.origin === loc.origin ? url.pathname + url.search : url.href;
    } catch (error) {
      // Shown as the page has it.
    }

    return (/^(post|dialog)$/i.test(method) ? method.toUpperCase() : 'GET') + ' ' + action;
  }

  /**
   * What a call that waits for the user's approval would change: the fields that changed in the form page_submit_form would
   * submit; or the field page_set_live_field would set and, as the page may submit its form because of it, the others that
   * changed there. Throws when the page does not have what the call names.
   */
  function planChanges(doc, loc, toolName, input) {
    requireCurrentPage(loc, input.page);

    if (toolName === 'page_submit_form') {
      var button = requireSubmitButton(doc, input.button, input.near);

      return { form: button.form, button: button, submitsTo: submitAddress(doc, loc, button.form, button), changes: changedFields(button.form) };
    }

    var field = requireField(doc, input.field);

    // The user is not asked to allow a change the page cannot take.
    requireEditable(field);
    requireFillable(field, fieldEditor(field));

    if (fieldPicker(field)) {
      requireChoice(input.value, fieldLabel(field));
    }

    var form = field.form || null;
    var before = fieldState(field);
    var option = fieldType(field) === 'select' ? findOption(field, input.value) : null;
    var after = typeof before.value === 'boolean'
      ? { shown: isTrue(input.value) }
      : fieldPicker(field) ? { shown: choiceNames(input.value).join(', ') } : { shown: option ? cleanText(option.text) : input.value == null ? '' : String(input.value) };
    var changes = [change(field, before, after, listFields(doc))];

    return { form: form, button: null, submitsTo: form ? submitAddress(doc, loc, form, null) : '', changes: form ? changes.concat(changedFields(form, field)) : changes };
  }

  // What the user was last shown, by the call that asks for it: the user allows that and nothing else.
  var shownCalls = new WeakMap();

  function callKey(toolName, input) {
    return JSON.stringify([toolName, input.button, input.field, input.value, input.page, input.near].map(cleanText));
  }

  function planState(doc, plan) {
    return JSON.stringify([Array.prototype.indexOf.call(doc.forms, plan.form), plan.button && submission(plan.button), plan.submitsTo, plan.changes]);
  }

  /**
   * What a call to page_submit_form or page_set_live_field would change on this page, for the user to see before they allow
   * it. Read from the page, so a model cannot leave anything out.
   *
   * @param {any} doc The document.
   * @param {any} loc Its location.
   * @param {string} toolName The tool the call is for.
   * @param {any} input The input of the call.
   * @returns {{ problem: 'otherPage' | 'notFound' | 'readOnly' | 'cannotFill' | null, changes: { label: string, before: string | boolean | null, after: string | boolean | null }[], inForm: boolean, submitsTo: string }}
   *   Why the call would change nothing: it is for another page, no single button or field fits it, the field is
   *   read-only, or it has an editor the tools cannot fill in. Else each field with
   *   its label and what it held and would hold, or null for what could not be read, whether they are in a form, and where
   *   that form goes, when it says so.
   */
  function describeChanges(doc, loc, toolName, input) {
    var plan = null;
    /** @type {'otherPage' | 'notFound' | 'readOnly' | 'cannotFill'} */
    var problem = 'notFound';

    rememberOriginals(doc);

    try {
      plan = planChanges(doc, loc, toolName, input);
    } catch (error) {
      // The call itself tells the agent why.
      problem = error.problem || problem;
    }

    if (!shownCalls.has(doc)) {
      shownCalls.set(doc, new Map());
    }

    shownCalls.get(doc).set(callKey(toolName, input), plan && planState(doc, plan));

    return plan
      ? { problem: null, changes: plan.changes, inForm: !!plan.form, submitsTo: plan.submitsTo }
      : { problem: isCurrentPage(loc, input.page) ? problem : 'otherPage', changes: [], inForm: false, submitsTo: '' };
  }

  // Throws when the user was shown something else than what the call would change now. An agent that shows nothing, or that
  // may act without asking, has nothing to compare.
  function requireAsShown(doc, loc, toolName, input) {
    var shown = shownCalls.get(doc);
    var key = callKey(toolName, input);

    if (!shown || !shown.has(key)) {
      return;
    }

    var state = shown.get(key);

    shown.delete(key);

    if (state !== planState(doc, planChanges(doc, loc, toolName, input))) {
      throw new Error('The page changed after the user was asked, so nothing was ' + (toolName === 'page_submit_form' ? 'submitted' : 'set') + '. Call ' + toolName + ' again, alone, so the user sees what it would save now.');
    }
  }

  // Why the browser would not submit a form, as "label: message" for each field it refuses. Empty when it would.
  function refusedFields(button) {
    if (button.form.noValidate || button.formNoValidate) {
      return '';
    }

    return Array.prototype.filter.call(button.form.elements, function (field) {
      return field.willValidate && !field.validity.valid;
    }).map(function (field) {
      return (fieldLabel(field) || field.name || field.id) + ': ' + cleanText(field.validationMessage);
    }).join('; ');
  }

  /**
   * Asks the site whether a page exists, with a HEAD request that downloads nothing. Only a 404 or 410 answer means it
   * does not: a page that refuses HEAD (405), sends to the login page, cannot be reached or takes longer than
   * PAGE_CHECK_MS to answer is opened as asked.
   *
   * @param {Function | undefined} fetchImpl The fetch function, or nothing to skip the check.
   * @param {string} href The address.
   */
  async function pageIsMissing(fetchImpl, href) {
    if (typeof fetchImpl !== 'function') {
      return false;
    }

    var request = new AbortController();
    var timer;
    var timeout = new Promise(function (resolve, reject) {
      timer = setTimeout(function () {
        reject(new Error('The site did not answer in time.'));
        request.abort();
      }, PAGE_CHECK_MS);
    });

    try {
      var response = await Promise.race([fetchImpl(href, { method: 'HEAD', credentials: 'same-origin', redirect: 'follow', signal: request.signal }), timeout]);

      return response.status === 404 || response.status === 410;
    } catch (error) {
      return false;
    } finally {
      clearTimeout(timer);
    }
  }

  function raise(field, type) {
    field.dispatchEvent(new Event(type, { bubbles: true }));
  }

  /**
   * Creates the page tools for a document.
   *
   * @param {{ doc: any, loc: any, isAdmin?: boolean, fetch?: Function, navigateDelayMs?: number, searchMs?: number }} options
   *   The document, its location, whether it is an admin page, the fetch function page_navigate checks that a page exists
   *   with (no check without it), how long page_navigate and page_submit_form wait after answering before the page goes
   *   away, and how long a picker may take to answer a search.
   */
  function createPageTools(options) {
    var doc = options.doc;
    var loc = options.loc;
    var navigateDelayMs = typeof options.navigateDelayMs === 'number' ? options.navigateDelayMs : 400;
    var askingForPage = false;
    var leavingUntil = 0;

    function requireStaying() {
      if (askingForPage || Date.now() < leavingUntil) {
        throw new Error('Another page is opening, so this call did nothing. Wait for that page, and read it first.');
      }
    }

    // How a call sets a field. One that waits for a picker checks again that it should go on: the page may be closing by
    // then, the user may have stopped the answer, which the chat says with isStopped, or opened another page of an app that
    // loads none for it, and the chat may no longer wait for the answer.
    function pageCall(client, isAllowed, requireShown) {
      var address = loc.href;
      var end = Date.now() + CALL_MS;

      return {
        isAllowed: isAllowed,
        searchMs: typeof options.searchMs === 'number' ? options.searchMs : SEARCH_MS,
        requireRunning: function () {
          requireStaying();

          if (client && typeof client.isStopped === 'function' && client.isStopped()) {
            throw new Error('The user stopped this answer, so the call did nothing.');
          }

          if (Date.now() > end) {
            throw new Error('The searches took too long, so nothing was set. Add fewer new choices in one call.');
          }
        },
        isSamePage: function () { return isCurrentPage(loc, address); },
        requireAsShown: requireShown,
      };
    }

    // Some agents run every call of a round, also those after the one that opens a page. The first one counts: what a
    // later one read or changed here would be lost or go unseen. A page that did not go away after all, as for a file to
    // download, can be used again. Clearing the highlights only removes outlines, and the user has a button for it.
    function whileStaying(tool) {
      if (tool.name === 'page_clear_highlights') {
        return tool;
      }

      var execute = tool.execute;

      tool.execute = function () {
        requireStaying();
        rememberOriginals(doc);

        return execute.apply(tool, arguments);
      };

      return tool;
    }

    function leave(action) {
      leavingUntil = Date.now() + navigateDelayMs + LEAVING_MS;
      announceClosing(leavingUntil);
      setTimeout(action, navigateDelayMs);
    }

    // Tells the chat on the page until when another page may take the place of this one, so it starts nothing that would
    // be cut off. Zero when no page opens after all.
    function announceClosing(until) {
      var win = doc.defaultView;

      if (win && typeof win.CustomEvent === 'function') {
        win.dispatchEvent(new win.CustomEvent('crestapps-webmcp-page-closing', { detail: { until: until } }));
      }
    }

    return [
      {
        name: 'page_get_info',
        title: 'Get page info',
        description: 'Describes the page the user has open: its title, address, description and main headings, and whether it is an admin page. To read what the page shows, use page_read_content.',
        inputSchema: { type: 'object', properties: {} },
        annotations: { readOnlyHint: true, untrustedContentHint: true },
        execute: function () {
          var meta = doc.querySelector(selectors.description);
          var headings = [];
          var all = doc.querySelectorAll(selectors.headings);

          for (var i = 0; i < all.length && headings.length < MAX_HEADINGS; i++) {
            var text = cleanText(all[i].textContent);

            if (text) {
              headings.push({ level: (all[i].tagName || '').toUpperCase() === 'H1' ? 1 : 2, text: text });
            }
          }

          return ({
            title: doc.title,
            url: loc.href,
            description: meta ? meta.getAttribute('content') : null,
            headings: headings,
            isAdmin: !!options.isAdmin,
          });
        },
      },
      {
        name: 'page_read_content',
        title: 'Read page content',
        description: 'Reads what the page shows in its main area: its text, what its form fields hold (next to their labels), and its tables as headers and rows (for example the records a list page shows). Menus and hidden parts are left out. Use page_list_form_fields for the fields\' names and choices before filling them, and page_list_links for its links, such as the one that edits a record.',
        inputSchema: { type: 'object', properties: {} },
        annotations: { readOnlyHint: true, untrustedContentHint: true },
        execute: function () {
          return readContent(doc);
        },
      },
      {
        name: 'page_list_links',
        title: 'List page links',
        description: 'Lists the links on the page that stay on this site, with their text and address: first the links in what the page shows, such as the one that edits a record, then the menus. A link in a row, card or list item has the name of its record (record), so you can tell the Edit link of one record from the next. Use it to find the page to open for a task. To open a record, filter by its name. When the page has more than 200 links, truncated is true: use filter to find the others.',
        inputSchema: {
          type: 'object',
          properties: {
            filter: { type: 'string', description: 'Only list links whose text or record has all of these words, such as a record\'s name.' },
          },
        },
        annotations: { readOnlyHint: true, untrustedContentHint: true },
        execute: function (input) {
          var words = cleanText(input && input.filter).toLowerCase().split(' ');
          var links = listLinks(doc, loc).filter(function (link) {
            var text = (link.text + ' ' + (link.record || '')).toLowerCase();

            return words.every(function (word) {
              return text.indexOf(word) >= 0;
            });
          });

          return links.length > MAX_LINKS ? { links: links.slice(0, MAX_LINKS), truncated: true } : { links: links };
        },
      },
      {
        name: 'page_navigate',
        title: 'Open page',
        description: 'Opens another page of this site in the current tab, where the user follows along. Open one page at a time: this page closes, so any other call made together with it or after it does nothing. First tell the user in one short sentence which page you open and why. Then read the page that opened before you choose the next one. Only addresses on this site are allowed; take them from page_list_links, and start a site path with /. Unsaved changes on the current page are lost: when a form on it was changed, ask the user first.',
        inputSchema: {
          type: 'object',
          properties: {
            url: { type: 'string', description: 'The address to open: a path that starts with "/", or a full address on this site, as page_list_links lists them.' },
          },
          required: ['url'],
        },
        execute: async function (input) {
          var address = cleanText(input && input.url);

          if (!address) {
            throw new Error('Give the address of the page to open. Call page_list_links to find it.');
          }

          // A bare relative path, such as "ArticlesAdmin", resolves against the current page and usually names a page
          // that does not exist: it is a guess, not an address the site gave.
          if (address.charAt(0) !== '/' && !ABSOLUTE_ADDRESS.test(address)) {
            throw new Error('"' + address + '" is not an address on this site. Give a path that starts with "/" or a full address on this site, as page_list_links lists them. Call page_list_links to find the page to open.');
          }

          var url = resolveSameOrigin(address, loc);

          if (!url) {
            throw new Error('Only addresses on this site can be opened. Call page_list_links to find the page to open.');
          }

          // The site takes a moment to answer, and a call made in that moment is also one too many.
          askingForPage = true;
          announceClosing(Date.now() + PAGE_CHECK_MS + navigateDelayMs + LEAVING_MS);

          var isMissing;

          try {
            isMissing = await pageIsMissing(options.fetch, url.href);
          } finally {
            askingForPage = false;
          }

          if (isMissing) {
            announceClosing(0);

            throw new Error('The site has no page at "' + url.pathname + url.search + '" (404). Do not guess addresses: call page_list_links to find the page to open.');
          }

          // Answer first and open the page a moment later, so the agent gets the result before this page (and
          // the chat connection on it) goes away. The chat finishes the reply on the server and shows it on the
          // next page.
          leave(function () {
            loc.assign(url.href);
          });

          return ({ navigatedTo: url.href });
        },
      },
      {
        name: 'page_list_form_fields',
        title: 'List form fields',
        description: 'Lists the fields on the page: key (what the other tools call the field), name, label, type, current value, whether it is required, the help text the page shows for it (hint), the limits it sets (min, max, step, minLength, maxLength, pattern), why the page refuses its value (error), the tab it is on (tab), whether the page hides it now (hidden), whether it shows a value nobody can type over (readOnly), whether the page failed to say what it holds (unreadable), whether it is in no form (outsideForm) and, for lists, the choices and whether several can be chosen (multiple). A searchable field has no list of choices, because it loads them while the user types: its value is the name of what is selected, and page_set_form_field searches for the name you give it. A long list shows its first 50 choices and the chosen ones, and optionCount says how many it has; page_set_form_field accepts any of them by value or text. When the page has more than 200 fields, truncated is true and fieldCount says how many it has; the others are still found by name, id or label. Hint, limits, error, tab, hidden, readOnly, unreadable, searchable and outsideForm are present only when they apply; use them to say what a field expects. A readOnly or unreadable field cannot be set: tell the user so when they ask about it. A hidden field is one the user does not see, usually because another choice on the form does not need it: do not fill it in unless you make that choice first. If the user asks for a value outside a field\'s limits, ask the user before you set it. Password and file fields are not listed.',
        inputSchema: { type: 'object', properties: {} },
        annotations: { readOnlyHint: true, untrustedContentHint: true },
        execute: function () {
          var all = listFields(doc);
          var keys = fieldKeys(all);

          function describe(field) {
            return describeField(field, keys);
          }

          if (all.length <= MAX_FIELDS) {
            return ({ fields: all.map(describe) });
          }

          // A form comes before the controls around it, such as a check box on every row of a list.
          var inForms = all.filter(function (field) {
            return !isOutsideForm(field);
          });

          return ({
            fields: inForms.concat(all.filter(isOutsideForm)).slice(0, MAX_FIELDS).map(describe),
            truncated: true,
            fieldCount: all.length,
          });
        },
      },
      {
        name: 'page_set_form_field',
        title: 'Set form field',
        description: 'Puts a value into one form field on the page, found by its key, name, id or label. It does not save or submit the form: the user reviews the change and saves it, or asks you to, with page_submit_form. For a field in no form (outsideForm), or in a form the page submits as soon as a field changes, use page_set_live_field. The result has the field\'s value before the change (previousValue), so the change can be undone by setting it back, and an error when the page refuses the new value. It outlines the field in red, so the user sees what to review before saving; page_clear_highlights removes the outlines.',
        inputSchema: {
          type: 'object',
          properties: {
            field: { type: 'string', description: 'The field\'s key, as page_list_form_fields lists it, or its name, id or label when no other field has the same.' },
            value: { description: FIELD_VALUE_DESCRIPTION },
          },
          required: ['field', 'value'],
        },
        annotations: { untrustedContentHint: true },
        execute: function (input, client) {
          var field = requireField(doc, input && input.field);

          if (isOutsideForm(field)) {
            throw new Error('The field "' + (fieldLabel(field) || cleanText(input.field)) + '" is in no form, so the page may apply a change to it at once. Use page_set_live_field, which asks the user first.');
          }

          return setField(field, input.value, pageCall(client, false, function () { }));
        },
      },
      {
        name: 'page_set_live_field',
        title: 'Change a field that applies at once',
        description: 'Puts a value into a field whose change the page may apply at once, such as a setting it saves as soon as it changes: a field in no form (outsideForm in page_list_form_fields), or one page_set_form_field refused because the page submits its form. Found by its key, name, id or label. The change may be in effect at once, so the user is asked to allow it first. Use it only for a change the user asked for; for any other field in a form, use page_set_form_field. The result has the field\'s value before the change (previousValue), and an error when the page refuses the new value.',
        inputSchema: {
          type: 'object',
          properties: {
            field: { type: 'string', description: 'The field\'s key, as page_list_form_fields lists it, or its name, id or label when no other field has the same.' },
            value: { description: FIELD_VALUE_DESCRIPTION },
            page: { type: 'string', description: 'The address of the page the field is on, as page_get_info answers it. The call is refused when the user has opened another page before allowing it.' },
          },
          required: ['field', 'value', 'page'],
        },
        annotations: { consequentialHint: true, untrustedContentHint: true },
        execute: function (input, client) {
          requireCurrentPage(loc, input && input.page);

          return setField(requireField(doc, input.field), input.value, pageCall(client, true, function () {
            requireAsShown(doc, loc, 'page_set_live_field', input);
          }));
        },
      },
      {
        name: 'page_submit_form',
        title: 'Save form',
        description: 'Presses the button of a form on the page, such as Save, Create or Publish. The change takes effect, so the user is asked to allow it first, and sees which fields changed. Use it only when the user asked you to save or submit; otherwise fill in the form and tell the user to review and save it. Fill in every field first and wait for the results: the user reviews the form before answering. Call it alone, because the page usually loads again and nothing you call together with it or after it runs. When the form refuses a value, it is not submitted, and the answer says which field. Then read the page to see whether it worked, and tell the user.',
        inputSchema: {
          type: 'object',
          properties: {
            button: { type: 'string', description: 'The whole text of the button to press, as the page shows it, such as Save.' },
            page: { type: 'string', description: 'The address of the page the form is on, as page_get_info answers it, so the user sees what is saved.' },
            near: { type: 'string', description: 'A text close to the button, such as the title of its form or the name of its record, when more than one button on the page has that text.' },
          },
          required: ['button', 'page'],
        },
        annotations: { consequentialHint: true, untrustedContentHint: true },
        execute: function (input) {
          requireCurrentPage(loc, input && input.page);

          var button = requireSubmitButton(doc, input.button, input.near);
          var refused = refusedFields(button);

          if (refused) {
            throw new Error('The form was not submitted, because the page refuses: ' + refused);
          }

          requireAsShown(doc, loc, 'page_submit_form', input);

          // Answer first, as page_navigate does: submitting usually loads a page, and this one goes away.
          leave(function () {
            button.click();
          });

          return ({ submitted: buttonText(button) });
        },
      },
      {
        name: 'page_highlight_field',
        title: 'Highlight form field',
        description: 'Outlines one form field on the page in red and scrolls it into view, so the user sees which field you mean. Use it when you explain a field or ask the user about one. It changes nothing in the form. The outline stays until page_clear_highlights removes it: for a new question, call that first, so only what you mean now is outlined. When the result says visible is false, the field is in a part of the page that is closed, such as another tab: tell the user where to find it (the field\'s tab, when it has one); the outline shows once they open that part. For anything else than a field, use page_highlight_element.',
        inputSchema: {
          type: 'object',
          properties: {
            field: { type: 'string', description: 'The field\'s key, as page_list_form_fields lists it, or its name, id or label when no other field has the same.' },
          },
          required: ['field'],
        },
        annotations: { readOnlyHint: true, untrustedContentHint: true },
        execute: function (input) {
          var field = requireField(doc, input && input.field);
          var visible = show(shownField(field, fieldEditor(field)));

          return ({ field: describeField(field), visible: visible });
        },
      },
      {
        name: 'page_highlight_element',
        title: 'Highlight page element',
        description: 'Outlines anything the page shows in red and scrolls it into view, found by its text, tooltip or name: a button, link, menu item, tab, heading, card, record in a table or list, or any other text. Use it to show the user where something is, such as the button to click. The text of a table cell outlines its row, and the title of a card its card. It clicks and changes nothing. matches says how many elements fit the text equally well: when it is more than 1, call it again with near, a text close to the one you mean, such as the name of the record in the same row. A link to a page of this site has its address (url), which page_navigate opens. When visible is false, the element is in a part of the page that is closed: tell the user where to find it (tab, when it has one). The outline stays until page_clear_highlights removes it: for a new question, call that first, so only what you mean now is outlined. For a form field, use page_highlight_field.',
        inputSchema: {
          type: 'object',
          properties: {
            text: { type: 'string', description: 'The text the element shows, as page_read_content or page_list_links reads it.' },
            near: { type: 'string', description: 'A text next to the element, such as the name of the record in its row, to tell apart elements with the same text.' },
          },
          required: ['text'],
        },
        annotations: { readOnlyHint: true, untrustedContentHint: true },
        execute: function (input) {
          var elements = findElements(doc, input && input.text, input && input.near);

          if (!elements.length) {
            throw new Error('Nothing on the page shows "' + cleanText(input && input.text) + '"' + (cleanText(input && input.near) ? ' near "' + cleanText(input.near) + '"' : '') + '. Call page_read_content and use a text it has.');
          }

          var element = elements[0];
          var isField = FIELD_TAGS.indexOf(element.tagName) >= 0;
          var result = {
            element: { type: (element.tagName || '').toLowerCase(), text: (isField ? fieldLabel(element) : readableText(element) || elementNames(element)[0] || '').substring(0, MAX_ELEMENT_TEXT_LENGTH) },
            visible: show(isField ? shownField(element, fieldEditor(element)) : element),
            matches: elements.length,
          };
          var tab = elementTab(element);
          var url = element.tagName === 'A' && !element.matches(selectors.actionLink) ? resolveSameOrigin(element.getAttribute('href'), loc) : null;

          return Object.assign(result, tab ? { tab: tab } : {}, url ? { url: url.href } : {});
        },
      },
      {
        name: 'page_clear_highlights',
        title: 'Clear highlights',
        description: 'Removes every red outline the page tools put on the page, and answers how many it cleared.',
        inputSchema: { type: 'object', properties: {} },
        annotations: { readOnlyHint: true },
        execute: function () {
          var cleared = 0;

          // Found by the mark, not among the listed fields: a field disabled since it was outlined is cleared too. A mark
          // the tools did not put there is only removed.
          Array.prototype.forEach.call(doc.querySelectorAll(selectors.highlighted), function (element) {
            if (ownOutlines.has(element)) {
              Object.assign(element.style, ownOutlines.get(element));
              ownOutlines.delete(element);
              cleared++;
            }

            element.removeAttribute(HIGHLIGHT_ATTRIBUTE);
          });

          return ({ cleared: cleared });
        },
      },
    ].map(whileStaying);
  }

  /**
   * Registers the page tools with the page's ModelContext.
   *
   * @param {any} modelContext The page's ModelContext (document.modelContext).
   * @param {{ doc: any, loc: any, isAdmin?: boolean, fetch?: Function }} options The document, its location, whether it
   *   is an admin page, and the fetch function page_navigate checks that a page exists with (no check without it).
   * @param {AbortSignal} [signal] Unregisters the tools when aborted.
   */
  function register(modelContext, options, signal) {
    var tools = registeredTools.get(modelContext);

    if (!tools) {
      tools = new Map();
      registeredTools.set(modelContext, tools);
    }

    return Promise.all(createPageTools(options).map(function (tool) {
      return modelContext.registerTool(tool, signal ? { signal: signal } : {}).then(function () {
        if (signal && signal.aborted) {
          return;
        }

        tools.set(tool.name, tool);

        if (signal) {
          signal.addEventListener('abort', function () {
            if (tools.get(tool.name) === tool) {
              tools.delete(tool.name);
            }
          }, { once: true });
        }
      }, function (error) {
        console.warn('The page tool "' + tool.name + '" could not be registered.', error);
      });
    }));
  }

  /**
   * Answers the page tool register() registered with a ModelContext under a name, with its execute callback, or null
   * when it registered none: another script may have registered a tool of that name first.
   *
   * @param {any} modelContext The ModelContext the tool was registered with.
   * @param {string} name The tool's name.
   */
  function getRegisteredTool(modelContext, name) {
    var tools = modelContext ? registeredTools.get(modelContext) : null;

    return (tools && tools.get(name)) || null;
  }

  window.CrestAppsWebMcpPageTools = {
    selectors: selectors,
    createPageTools: createPageTools,
    register: register,
    getRegisteredTool: getRegisteredTool,
    describeChanges: describeChanges,
    addPicker: addPicker,
  };

  if (window.document && window.document.modelContext) {
    // Before the user changes the first field: with the keyboard, the mouse or a finger.
    ['focusin', 'pointerdown'].forEach(function (type) {
      window.document.addEventListener(type, function () { rememberOriginals(window.document); }, true);
    });

    var config = window.crestAppsWebMcp && window.crestAppsWebMcp.config;

    register(window.document.modelContext, {
      doc: window.document,
      loc: window.location,
      fetch: typeof window.fetch === 'function' ? window.fetch.bind(window) : undefined,
      isAdmin: !!(config && config.isAdmin),
    });
  }
})();
