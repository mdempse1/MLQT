# Spell Checking

MLQT includes built-in spell checking for Modelica description strings and documentation annotations. This helps catch typos in the text that is visible to users of your library — both the short descriptions that appear in component browsers and the full HTML documentation.

## Reviewing Spelling Findings

Spelling findings appear in the **Code Review** findings table alongside other style checking findings. Each finding shows the misspelled word, which model it is in, and the line number where it appears.

### Finding a Misspelled Word

When you click a spelling finding in the findings table, MLQT opens the corresponding model and scrolls the code view so the misspelled word is brought into view — so you don't have to hunt for it. The word is **highlighted inline** with a wavy red underline in the rendered Modelica source.

To act on the word — see suggestions, correct it, add it to your dictionary, or ignore it — **right-click the underlined word** in the code view. See [Correcting Spelling from the Code View](#correcting-spelling-from-the-code-view) below.

![Screenshot: The Code Review page with a misspelled word, "efficiancy", underlined by a wavy red line in both the description string and the documentation annotation. The correction menu is open just below the word, headed "Misspelled: efficiancy", listing suggestions with "efficiency" among them, a "Replace with" field, and the Add to Dictionary, Ignore and Close buttons. The findings table beneath reports the same word in the description and in the documentation info.](Images/spell-checking-1.png)

## Correcting Spelling from the Code View

Misspelled words are **highlighted inline** (wavy red underline) in the rendered Modelica source on the Code Review page. Right-clicking a highlighted word opens a correction menu, letting you fix a typo without leaving the page and have the change written to disk immediately.

1. Right-click a highlighted misspelled word in the rendered code.
2. A correction menu appears just below the word (so it never covers it), automatically nudged to stay within the screen edges. It offers:

   | Option | Action |
   |--------|--------|
   | **Suggestions** | A list of possible correct spellings. Near matches from the repository's accepted spellings come first — mistype a term your team has accepted and the accepted spelling is what you want, not whatever the English dictionary makes of it — followed by the language dictionaries' own suggestions. Click one to apply it in place. |
   | **Replace with** | A text field for typing your own replacement; press **Enter** or click **Apply**. |
   | **Add to Dictionary** | Adds the word to the accepted spellings of the repository this class belongs to. Clicking a possessive records the word itself (`Stodola's` is listed as `Stodola`), since the possessive is then accepted anyway. The word is immediately accepted and **all** findings it covers in that repository are removed. Disabled for classes that belong to no repository. |
   | **Ignore** | Accepts the word **in this class only** (and any class nested in it): MLQT writes `__MLQT(spelling="<word>")` onto the class and saves the file, then removes the findings for that word in that class. The waiver is in the source, so it survives re-formatting, is shared with the team when committed, and is honoured by the desktop app, the CLI and the MCP server alike. A possessive is recorded as the word itself (`Stodola's` is listed as `Stodola`). Use it for a term that is right *here*; use **Add to Dictionary** for one the whole repository uses. |
   | **Close** | Closes the menu without taking any action. |

3. When you apply a correction, MLQT replaces the word, **saves the file to disk**, re-parses it, and clears the resolved finding.

![Screenshot: The Code Review page with a misspelled word, "efficiancy", underlined by a wavy red line in both the description string and the documentation annotation. The correction menu is open just below the word, headed "Misspelled: efficiancy", listing suggestions with "efficiency" among them, a "Replace with" field, and the Add to Dictionary, Ignore and Close buttons. The findings table beneath reports the same word in the description and in the documentation info.](Images/spell-checking-1.png)

The replacement is **whole-word and case-sensitive**, and is only applied inside description strings and documentation prose. Occurrences inside HTML links (`href`s), inside an address written out in the text, and in `<code>`, `<pre>`, `<tt>`, `<kbd>` or `<samp>` blocks are deliberately left untouched, so correcting a word never breaks a link or a code example. If the correction would produce code that fails to parse, the change is aborted and the file is left unchanged.

The rest of the file is left exactly as it was, including its line endings — the corrected word is the only change, so the correction shows up in version control as a one-word diff.

After a correction is applied, the code view reloads but keeps your current scroll position (both vertical and horizontal), so you stay where you were in the file rather than jumping back to the top-left.

> **Note:** This corrects spelling only. Repairing **broken links** in documentation is a separate, planned feature — the spelling correction is careful not to disturb links, but it does not fix ones that are already broken.

### Line Numbers

Spelling findings report the actual line where the misspelled word appears, even within multi-line strings. For documentation annotations that span many lines of HTML, the line number points to the specific line containing the typo, not the line where the annotation starts.

## What Gets Checked

Spell checking covers two types of text in Modelica code:

### Description Strings

Description strings are the short text that appears after a class or component declaration:

```modelica
model HeatExchanger "Counter-flow heat exchanger with configurable geometry"
  parameter Real U = 500 "Overall heat transfer coefficeint";  // typo: "coefficeint"
end HeatExchanger;
```

When **Spell check every description string** is enabled, MLQT checks these strings for every class, component, parameter, and constant in your library.

### Documentation Annotations

Documentation annotations contain the HTML content shown in model documentation dialogs:

```modelica
annotation(Documentation(info="<html>
<p>This model implments a counter-flow heat exchanger.</p>  <!-- typo: "implments" -->
</html>"));
```

When **Spell check all documentation** is enabled, MLQT checks both the `info` and `revisions` sections of `Documentation` annotations.

## What Is Not Checked

The spell checker is designed to minimize false positives. The following are automatically skipped:

| Skipped Item | Reason |
|-------------|--------|
| **Modelica keywords** | `model`, `equation`, `parameter`, `extends`, etc. |
| **camelCase and PascalCase identifiers** | `myVariable`, `TimeStep`, `heatTransfer` |
| **ALL_CAPS words** | `MAX_PRESSURE`, `DEFAULT_VALUE` (treated as constants/acronyms) |
| **Words with digits** | `v2`, `step1`, `h20` |
| **Words with dots, underscores, or slashes** | `Modelica.Blocks.Sources`, `file_path`, `path/to/file` |
| **Single characters** | `x`, `T`, `p` |
| **Addresses** | A web address (anything with a scheme, such as `https://`, `modelica://` or `file:///`, or a host starting `www.`), an e-mail address, or a dotted host name ending in a common top-level domain, written out in the text. Nothing in one is checked, and a correction never changes one |
| **HTML tag names** | `html`, `body`, `div`, `pre` (inside documentation) |
| **Content inside `<code>`, `<pre>`, `<tt>`, `<kbd>` and `<samp>`** | Code, file names, commands and tool names are not prose: write `<code>OMEdit</code>` and the word is not checked |
| **HTML entities** | `&Delta;`, `&zeta;`, `&rho;` and their decoded Unicode characters |
| **Component and variable names in scope** | If a model declares `Real rflx`, the word "rflx" is valid within that model's descriptions, wherever in the class it is declared |
| **Names inherited from base classes** | Everything the model inherits through `extends`, at any depth, counts too — so a description referring to a port or parameter that a base class declares is not flagged. A short class (`model Fast = Motor(J = 0.1)`) has its base's names as the long form would, and an enumeration type has its own literals. All of these hold in the class's description and in its documentation, written plain, in bold or italics, or in a table cell |
| **The fields of a component's type** | The public components of each component's class, one level down, count too — so documentation that lists the fields of the record a model is given (`JInput` for `data.JInput`), or writes `dcee.ie`, is not flagged. A field of a field, and a protected field, still are |
| **Class names from your library and the libraries it uses** | The name of any class in the library being checked, or in a library its `uses(...)` annotation declares (e.g., "Step", "Integrator", "PID" for a library that uses `Modelica`), is treated as a valid word. Other loaded libraries do not count — a tool's library folder loaded for reference does not change what is reported, so the desktop app, `mlqt check` and the MCP server agree whatever else each has loaded |
| **Modelica and engineering terms** | A built-in list covers the vocabulary no English dictionary has: the language and its tools ("Modelica", "Dymola", "FMUs", "redeclaration"), and engineering, thermodynamic, electrical and mathematical terms ("revolute", "enthalpy", "isentropic", "thyristor", "airgap", "quaternions", "Hessenberg"). Terms whose British and American spellings differ are only accepted in the [language you selected](#language-dictionaries) — a `en_US` repository accepts "linearization" and still reports "linearisation" |

## Enabling Spell Checking

Spell checking is controlled by two independent rules, set per repository. Each is an **Off / Info / Warning / Error** row rather than a switch, so a repository can report misspellings without failing CI, or set them to **Error** and gate on them:

1. Navigate to **Settings > Manage Repositories** and click the repository
2. Under **Spell checking**, enable one or both:
   - **Spell check every description string**
   - **Spell check all documentation**
3. Click **Apply**

Spell checking runs as part of the background style checking process. After enabling, findings appear in the **Code Review** findings table.

## Language Dictionaries

MLQT ships with English (US) and English (UK) dictionaries. You can select which dictionaries are active and import additional languages.

### Selecting Active Dictionaries

In **Settings > Manage Repositories**, click the repository and look under **Spell checking**: below the two severity rows, once at least one of them is not **Off**, a **Language dictionaries** multi-select dropdown shows all available dictionaries. Select the languages this repository should be checked against — a word is considered correct if it appears in **any** of the selected dictionaries.

By default, both English (US) and English (UK) are selected; selecting none falls back to those two.

The choice belongs to the repository and is saved to its `.mlqt/settings.json`, so a library of German documentation and a library of English documentation can each be checked properly, and `mlqt check` in CI uses the same dictionaries the app did.

The dictionaries themselves are installed per machine, though, while the setting is committed. If this machine has no dictionary for a language the settings ask for, MLQT says so beneath the dropdown — without the warning the words would quietly be judged by whatever languages remain, or by nothing at all.

### Importing a New Language

To add support for a new language:

1. Obtain the Hunspell dictionary files for your language. You need two files:
   - A `.aff` file (affix rules) — e.g., `de_DE.aff`
   - A `.dic` file (word list) — e.g., `de_DE.dic`

   Free Hunspell dictionaries for many languages are available from [LibreOffice dictionaries](https://github.com/LibreOffice/dictionaries) and [other open-source sources](https://wiki.documentfoundation.org/Language_support_of_LibreOffice).

2. Click the **Import Language** button (next to the dictionary dropdown)
3. Select the `.aff` file in the file picker — MLQT will automatically look for the matching `.dic` file in the same directory
4. The imported dictionary is copied to your user profile and immediately available for selection

Imported dictionaries are stored at `%LocalAppData%/MLQT/Dictionaries/` and persist across application restarts. They are shown in the dropdown with an "(imported)" label.

Because the language selection is committed with the repository while the dictionaries themselves are installed per machine, a repository can ask for a language the machine does not have. MLQT says so rather than quietly checking those words against the remaining languages — the app shows a warning, the MCP server returns a note with the results, and `mlqt check` writes a warning to stderr. If the missing one was the only language, every word is reported as misspelled, and the warning says that too.

### Dictionary Selection Per Repository

Each repository can have its own set of active dictionaries. This is useful when different libraries are documented in different languages — for example, one library might use English documentation while another uses German.

There is no application-level language setting: the selection exists only per repository. A repository with no language selected is checked against the bundled English (US) and English (UK) dictionaries.

## Accepted Spellings (Custom Dictionary)

Every library has words that no language dictionary knows and that are not mistakes — company and
product names, domain terminology, abbreviations. Each repository keeps its own list of these, in
`.mlqt/dictionary.txt` inside the working copy, next to the repository's other MLQT settings.

The list is a plain text file, one word per line, sorted, with `#` comment lines allowed. It is meant
to be committed with the code, and editing it outside MLQT is fine — a list that arrives with a
version-control update, or that you edit in a text editor, is picked up on the next check without
restarting. That is the point of storing it in the repository: the desktop app and
a CI run of `mlqt check` read the same file, so they accept the same words and report the same
spelling findings. A list kept on one machine could not do that — a word accepted on a developer's
laptop was still a finding in CI, with nothing in either result to explain the difference.

`mlqt check` looks for the list in the `.mlqt` its settings came from and then upwards from the
library, and names the file it used (or the path it tried) in its stderr notes — so if a CI run
reports words you know are accepted, its own output says which list it read. See
[cli.md](cli.md#accepted-spellings).

The trade-off is that a word applies only to the repository it was added to. A term used in three
libraries in three repositories has to be accepted in all three. There is no shared list.

### Managing Accepted Spellings

The word list is in **Settings > Manage Repositories**, under the repository's spell-check options, inside
the **Accepted spellings** expandable section:

- **Add a word** — Type a word in the text field and press Enter or click the **+** button. Case is
  ignored when checking, so a word only needs listing once however it is capitalised, and the 
  possessive of a listed word is accepted without listing it separately
- **Remove a word** — Click the close icon on the word's chip
- **Filter** — Use the filter text field to search within the word list
- **Import** — Merge words from a text file (one word per line). Existing words are kept; duplicates
  are ignored.
- **Export** — Save this repository's list to a text file, for example to seed another repository

Words can also be added straight from a spelling finding — see below.

### Words From an Earlier Version

Versions before the list moved into the repository kept one machine-wide list at
`%LocalAppData%/MLQT/custom_dictionary.txt`. That file is no longer read when checking. If it exists,
the **Accepted spellings** section shows an extra **Import machine list** button that copies its words
into the repository you are looking at; commit `.mlqt/dictionary.txt` afterwards to share them. Import
it into each repository that needs those words — the old file is left alone, so you can do this at
whatever pace suits.

### Adding Words from Code Review

The fastest way to accept a word is from a spelling finding on the Code Review page — right-click
the underlined word in the code view and choose **Add to Dictionary**. The word goes into the list of
custom words that belong to the repository that owns the class you are looking at, not into whichever repository is selected in
settings. See [Correcting Spelling from the Code View](#correcting-spelling-from-the-code-view) above.

If the class belongs to no repository — a library loaded on its own, or one reconstructed from a
vendor's encrypted documentation — there is nowhere to write the word that a check would read back,
so **Add to Dictionary** is disabled and says why.

## Tips

- **Enable spell checking after initial library setup.** For large libraries with many existing description strings, you may get a large number of findings initially. Consider reviewing and fixing them in batches, using "Add to Dictionary" liberally for domain-specific terms.

- **Build up the word list early, and commit it.** The first time you enable spell checking on a library, spend some time accepting your project's common terms. This significantly reduces noise in subsequent checks — and because `.mlqt/dictionary.txt` is committed, everyone on the team and every CI run starts from the same list rather than rebuilding it.

- **Use "Add to Dictionary" from Code Review.** This is much faster than navigating to Settings each time — click the finding to jump to the word, right-click the underlined word, and choose "Add to Dictionary". It also puts the word in the right repository for you.

- **Different languages for different repositories.** If your team maintains libraries documented in different languages, set the appropriate dictionaries in each repository's settings — the language choice is made per repository, so each library is checked against its own.

- **Import dictionaries once, use everywhere.** Imported language dictionaries are stored in your user profile and available across all projects and repositories. You only need to import a dictionary once.
