---
name: naming-conventions
description: "Naming convention checking - NamingValidator, NamingStyle, presets, the FollowNamingConvention visitor and exception names. Use when working on naming rules or their settings."
---

# Naming Convention Checking Skill

This skill covers the naming convention checking system used to validate Modelica class names, variable names, parameter names, and constant names against configurable conventions. It spans the ModelicaParser, ModelicaGraph, and MLQT.Shared projects.

## Overview

The naming convention system checks that identifiers in Modelica code follow a chosen naming style. It supports granular control per class type (model, function, block, connector, etc.) and per element visibility (public vs protected) and category (variable, parameter, constant).

**Default convention** (Modelica Standard): PascalCase for all class types except functions (camelCase), camelCase for all element names. Underscore suffixes for direction indicators (e.g., `pressure_in`, `T_a`) are allowed by default.

## Architecture

```
ModelicaParser (core logic, no service dependencies)
  StyleRules/
    NamingStyle.cs              - Enum: Any, CamelCase, PascalCase, SnakeCase, UpperCase
    NamingConventionConfig.cs   - Parser-layer config record (no ModelicaGraph dependency)
    NamingValidator.cs          - Pure static validation logic, no ANTLR dependencies
    FollowNamingConvention.cs   - ANTLR visitor extending VisitorWithModelNameTracking

ModelicaGraph (orchestration + settings)
  NamingConventionSettings.cs   - Serializable settings with flat properties for JSON
  NamingConventionPresets.cs    - Factory methods for predefined presets
  StyleCheckingSettings.cs      - FollowNamingConvention bool + NamingConvention property
  StyleChecking.cs              - Wires FollowNamingConvention visitor into RunStyleChecking()

MLQT.Services
  Checking/StyleCheckContext.cs - Builds the NamingConventionConfig once per run, not per class

MLQT.Shared (UI)
  Components/NamingStyleSelect.razor(.cs)    - Reusable MudSelect<NamingStyle> wrapper
  Components/SettingsRepositories.razor(.cs) - The naming convention settings panel (per repository;
                                               style settings are only set per repository)
```

The rule id is `RuleIds.NamingConvention` (`MLQT.Naming.Convention`), in `RuleCatalog` under the
"Naming" category; it is off unless configured.

## NamingStyle Enum

**File:** `ModelicaParser/StyleRules/NamingStyle.cs`

```csharp
public enum NamingStyle { Any, CamelCase, PascalCase, SnakeCase, UpperCase }
```

- `Any` — No enforcement, all names accepted
- `CamelCase` — Starts lowercase, no underscores (e.g., `myVariable`)
- `PascalCase` — Starts uppercase, no underscores (e.g., `MyModel`)
- `SnakeCase` — All lowercase with underscores (e.g., `my_variable`)
- `UpperCase` — All uppercase with underscores (e.g., `MY_CONSTANT`)

## NamingValidator

**File:** `ModelicaParser/StyleRules/NamingValidator.cs`

Static utility with no ANTLR dependencies. All methods are pure functions.

| Method | Purpose |
|--------|---------|
| `IsValid(name, style, allowSuffixes)` | Main entry point — checks name against style with optional suffix stripping |
| `IsValid(name, style, allowSuffixes, additionalPatterns)` | Overload that also checks pre-compiled `IReadOnlyList<Regex>?` patterns if base style fails |
| `IsCamelCase(name)` | Starts lowercase, no underscores |
| `IsPascalCase(name)` | Starts uppercase, no underscores |
| `IsSnakeCase(name)` | All lowercase + underscores + digits, no leading/trailing/double underscores |
| `IsUpperCase(name)` | All uppercase + underscores + digits, no leading/trailing/double underscores |
| `IsShortAbbreviation(name)` | Letter followed by only digits (T, P3, V12) — always valid |
| `StripSuffix(name)` | Strips last `_segment`; returns `(baseName, suffix)` |
| `SanitizePattern(pattern)` | Strips accidental outer `[`/`]` brackets when inner content has `^`/`$` anchors |

**Key behaviors of `IsValid`:**
1. `null`/empty names → always valid
2. `NamingStyle.Any` → always valid
3. Short abbreviations (letter + digits) → always valid (before and after suffix stripping)
4. Suffix stripping (when enabled): strip the last `_segment`, check base name against style

## NamingConventionConfig

**File:** `ModelicaParser/StyleRules/NamingConventionConfig.cs`

Parser-layer config record passed into the visitor. Uses a `record` type to support `with` expressions in tests.

```csharp
public record NamingConventionConfig
{
    public Dictionary<string, NamingStyle> ClassNamingRules { get; init; } = new();
    public NamingStyle PublicVariableNaming { get; init; }
    public NamingStyle PublicParameterNaming { get; init; }
    public NamingStyle PublicConstantNaming { get; init; }
    public NamingStyle ProtectedVariableNaming { get; init; }
    public NamingStyle ProtectedParameterNaming { get; init; }
    public NamingStyle ProtectedConstantNaming { get; init; }
    public bool AllowUnderscoreSuffixes { get; init; }
    public HashSet<string> ExceptionNames { get; init; } = [];
    public Dictionary<string, List<string>> AdditionalPatterns { get; init; } = new();

    public static class SlotKeys { /* constants for all 15 slot keys */ }
}
```

The `ClassNamingRules` dictionary is keyed by Modelica class keyword: `"model"`, `"function"`, `"block"`, `"connector"`, `"record"`, `"type"`, `"package"`, `"class"`, `"operator"`.

`ExceptionNames` contains names that bypass all convention checks (case-sensitive). Used for product names or established abbreviations like "HVAC" or "OMC".

`AdditionalPatterns` contains per-slot regex patterns. A name is valid if it matches the base style OR any pattern for its slot. Keys are from the nested `SlotKeys` class: class types use the same keys as `ClassNamingRules`; element categories use `"publicVariable"`, `"publicParameter"`, `"publicConstant"`, `"protectedVariable"`, `"protectedParameter"`, `"protectedConstant"`. Patterns are matched against the full original name (not suffix-stripped).

## FollowNamingConvention Visitor

**File:** `ModelicaParser/StyleRules/FollowNamingConvention.cs`

Extends `VisitorWithModelNameTracking`. Follows the same patterns as `PublicParametersAndConstantsHaveDescription.cs`.

### State Tracking

| Field | Purpose |
|-------|---------|
| `_isPublic` | Reset to `true` in `OnClassEntered()`, toggled in `VisitComposition()` |
| `_currentElementCategory` | Set in `VisitComponent_clause()` from `type_prefix` |
| `_classTypeStack` | Pushed in `VisitClass_definition()`, popped in `OnClassExited()` |
| `_pendingClassName/Type/Line` | Deferred class name check (see below) |
| `_compiledPatterns` | Regex patterns per slot, built in the constructor from `config.AdditionalPatterns` through the static, process-wide `_patternCache` |

### Deferred Class Name Checking

The class name must be checked after the base class pushes the model name onto the stack (so violations report the correct model). The pattern:

1. `VisitClass_definition()` — stores class name, type, and line in `_pending*` fields, then calls `base.VisitClass_definition()` (which pushes the model name)
2. `OnClassEntered()` — reads pending fields, calls `CheckClassName()`, clears pending fields

### Class Type Extraction

From `class_prefixes` grammar rule, checked most specific first: function > connector > record > model > block > type > package > operator > class.

### Element Name Checking

In `VisitComponent_declaration()`:
1. Extract name from `declaration().IDENT().GetText()`
2. Strip surrounding single quotes from quoted identifiers (`'r_0'` → `r_0`)
3. Strip array subscripts (`name[3]` → `name`)
4. Check against exception names
5. Determine style from `_isPublic` + `_currentElementCategory`
6. Call `NamingValidator.IsValid()` with suffix settings
7. Add violation if invalid

### Violation Messages

- `"Class name 'myModel' should be PascalCase (model)"`
- `"Variable name 'MyVar' should be camelCase (public variable)"`
- `"Parameter name 'BadParam' should be camelCase (protected parameter)"`
- `"Constant name 'myConst' should be UPPER_CASE (public constant)"`

## NamingConventionSettings

**File:** `ModelicaGraph/NamingConventionSettings.cs`

Serializable settings model with flat properties for clean JSON serialization. Lives in ModelicaGraph so it can reference `NamingStyle` from ModelicaParser.

Key methods:
- `ToConfig()` — Converts flat properties to `NamingConventionConfig` dictionary for the visitor
- `Equals(NamingConventionSettings)` — Value equality for change detection in UI
- `Clone()` — Deep copy for backup/restore in settings dialogs

Properties match the `NamingConventionConfig` fields plus:
- `PresetName` — Display name of the current preset (or "Custom")
- `ExceptionNames` — `List<string>` of names that bypass all checks
- `AdditionalPatterns` — `SortedDictionary<string, List<string>>` (ordinal) of per-slot regex patterns (keys from `NamingConventionConfig.SlotKeys`); sorted so a committed `.mlqt/settings.json` does not reorder on save
- Per-class-type properties (`ModelNaming`, `FunctionNaming`, `BlockNaming`, ... `OperatorNaming`) where the config has the `ClassNamingRules` dictionary

## NamingConventionPresets

**File:** `ModelicaGraph/NamingConventionPresets.cs`

Three predefined presets:

| Preset | Classes | Functions | Elements | Constants |
|--------|---------|-----------|----------|-----------|
| **Modelica Standard** | PascalCase | camelCase | camelCase | camelCase |
| **snake_case** | snake_case | snake_case | snake_case | snake_case |
| **Modelica + UPPER_CASE Constants** | PascalCase | camelCase | camelCase | UPPER_CASE |

`All` property returns `IReadOnlyList<(string Name, Func<NamingConventionSettings> Factory)>`.

## Wiring in StyleChecking.RunStyleChecking()

**File:** `ModelicaGraph/StyleChecking.cs`

```csharp
if (settings.FollowNamingConvention)
{
    // Built once per run by StyleCheckContext and passed in; the fallback serves single-class callers
    var config = namingConfig ?? settings.NamingConvention.ToConfig();
    RunRule(new FollowNamingConvention(config, basePackage), parsedCode, findings, timings);
}
```

## StyleCheckingSettings

**File:** `ModelicaGraph/StyleCheckingSettings.cs`

| Property | Type | Default | Purpose |
|----------|------|---------|---------|
| `FollowNamingConvention` | `bool` | `false` | Master toggle - a facade over `RuleSeverities[MLQT.Naming.Convention]` |
| `NamingConvention` | `NamingConventionSettings` | Modelica Standard defaults | Full naming convention configuration |

Both are per-repository settings (`Repository.StyleSettings`). A change to `NamingConvention` counts
as a change to what is checked: `StyleCheckingSettings.ChecksDifferFrom` compares it.

## JSON Serialization

When `FollowNamingConvention` is enabled, the `NamingConvention` object is serialized into `.mlqt/settings.json`:

```json
{
    "FollowNamingConvention": true,
    "NamingConvention": {
        "PresetName": "Custom",
        "ModelNaming": 2,
        "FunctionNaming": 1,
        "PublicVariableNaming": 1,
        "PublicConstantNaming": 1,
        "AllowUnderscoreSuffixes": true,
        "ExceptionNames": ["HVAC"],
        "AdditionalPatterns": {
            "model": ["^[A-Z][a-zA-Z]+(_\\d+)+$"]
        }
    }
}
```

Backward compatibility: existing JSON files without `NamingConvention` or `AdditionalPatterns` deserialize with defaults (Modelica Standard, empty patterns).

## UI Components

### NamingStyleSelect.razor

Reusable `MudSelect<NamingStyle>` wrapper with five options: Any (no check), PascalCase, camelCase, snake_case, UPPER_CASE. Includes an optional per-slot regex pattern editor.

Parameters: `Label`, `Value`, `ValueChanged`, `SlotKey` (string), `Patterns` (List\<string\>?), `PatternsChanged` (EventCallback).

When `SlotKey` is non-empty, a filter icon button appears next to the dropdown. A `MudBadge` shows the pattern count when > 0. Clicking the icon toggles the pattern editor panel, which contains:
- Helper text explaining regex matching on full name
- Monospace text input + Add button with regex validation (`RegexParseException` catch)
- `MudChipSet` showing existing patterns as closeable monospace chips

### Settings Panel (SettingsRepositories.razor)

The naming convention panel, shown when `FollowNamingConvention` is enabled (the toggle itself is
one of `RuleSettingsLayout.PickersIn(RuleSettingsLayout.Naming)`):

- **Preset selector** — Dropdown with all presets + "Custom"
- **Class Names section** — 9 `NamingStyleSelect` dropdowns (model, function, block, connector, record, type, package, class, operator)
- **Public Elements section** — 3 dropdowns (variables, parameters, constants)
- **Protected Elements section** — 3 dropdowns (variables, parameters, constants)
- **Allow underscore suffixes** — Toggle switch
- **Exception Names** — Text field + add button + chip set for removal

When any individual value changes, `PresetName` is set to "Custom". When a preset is selected, all values are replaced with the preset defaults.

### Code-behind Methods

| Method (SettingsRepositories.razor.cs) | Purpose |
|------------------------------|---------|
| `OnRepoPresetChanged(name)` | Apply preset or set "Custom" |
| `OnRepoNamingStyleChanged(action)` | Apply change + set "Custom" |
| `AddRepoExceptionName()` | Add to exception list |
| `RemoveRepoExceptionName(name)` | Remove from exception list |
| `GetRepoPatterns(slotKey)` | Get pattern list for slot (creates empty list if absent) |
| `OnRepoPatternsChanged(slotKey, patterns)` | Update patterns + set "Custom" |

### Change Detection

`StyleCheckingSettings.ChecksDifferFrom(other)` includes `!NamingConvention.Equals(other.NamingConvention)`, so a naming convention change triggers style re-checking.

## Test Files

| Test File | Coverage |
|-----------|----------|
| `ModelicaParser.Tests/StyleRuleChecks/NamingValidatorTests.cs` | IsCamelCase, IsPascalCase, IsSnakeCase, IsUpperCase, StripSuffix, IsShortAbbreviation, IsValid integration, additional regex patterns |
| `ModelicaParser.Tests/StyleRuleChecks/FollowNamingConventionTests.cs` | Class names, element names, visibility, suffixes, nested classes, array subscripts, short abbreviations, exception names, quoted identifiers, per-slot additional patterns |
| `ModelicaGraph.Tests/NamingConventionSettingsTests.cs` | AdditionalPatterns in ToConfig, Equals, Clone; empty list filtering; order-independent comparison |
| `ModelicaGraph.Tests/NamingConventionPresetsTests.cs` | The three presets and `All` |

## Key Design Decisions

1. **Two-layer config** — `NamingConventionConfig` (record in ModelicaParser) avoids circular dependency; `NamingConventionSettings` (class in ModelicaGraph) handles serialization
2. **Deferred class name checking** — Pending fields ensure `CurrentModelName` is correct when violations are reported
3. **Short abbreviation bypass** — Letter+digits names (T, P3, V12) are always valid — common in Modelica for physical variables
4. **Exception names are case-sensitive** — "HVAC" is different from "Hvac"
5. **Suffix stripping applies to both class and element names** — When `AllowUnderscoreSuffixes` is enabled, both class names (e.g., `HeatExchanger_simple`) and element names (e.g., `pressure_in`) have the trailing suffix stripped before checking
6. **Array subscript stripping** — `name[3]` → `name` before checking (defensive, as ANTLR grammar typically separates these)
7. **Quoted identifier handling** — Modelica allows quoted identifiers (Q_IDENT grammar rule) like `'r_0'` where single quotes are part of the token text. Both class names and element names have quotes stripped via `StripQuotes()` before convention checking. This ensures `'r_0'` → `r_0` → suffix strip → `r` → valid single char.
8. **`record` for config** — Enables `with` expressions in tests for easy config variation
9. **Nested classes skipped, bar replaceable and redeclare ones** — `VisitorWithModelNameTracking` skips a standalone nested class definition (depth > 1). Each has its own `ModelNode` and is checked independently, preventing duplicate violations when a parent package's code includes nested class source. A nested `replaceable` or `redeclare` class cannot be stored on its own, so it is walked as an element of its parent (`IsNonStandaloneElementClass`) and its names are checked there
10. **Per-slot additional patterns** — Each naming slot can have regex patterns that supplement the base style. A name is valid if it matches the base style OR any pattern. Keys use `NamingConventionConfig.SlotKeys` constants
11. **Patterns match full original name** — Regex patterns are matched against the original name, not the suffix-stripped version, giving pattern authors full control
12. **Pre-compiled regex with timeout** — Patterns are compiled with `RegexOptions.Compiled` and a 5-second `PatternTimeout`, once per process: a static `_patternCache` keyed by pattern text is shared by every visitor (one is built per class, and recompiling cost ~8ms per class). 100ms was too short - healthy patterns timed out during a parallel check of a large library. Invalid patterns are cached as null and silently skipped
13. **Adding patterns sets preset to "Custom"** — Consistent with how changing any naming style value switches away from a preset
14. **Pattern sanitization** — `NamingValidator.SanitizePattern()` strips accidental outer `[`/`]` brackets from patterns when the inner content contains regex anchors (`^` or `$`). This handles patterns manually entered in settings JSON with unintended bracket wrapping (e.g., `[^[A-Z]...$]` → `^[A-Z]...$`). Applied both in the `FollowNamingConvention` constructor during compilation and in `NamingStyleSelect.AddPattern()` during UI input
