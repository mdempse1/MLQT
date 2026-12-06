# External Resources

The External Resources tab provides a comprehensive view of all non-Modelica files referenced by your libraries — data files, C/C++ source code, compiled libraries, images, and documentation. It helps you understand what external dependencies your models have, verify that referenced files exist, and identify which models use each resource.

To open this view, click on the **External Resources** tab (the folder icon) in the right panel.

![Screenshot: The full External Resources tab showing the file type filter chips at the top, the resource tree on the left showing directories and files, and the detail panel on the right showing a selected file with its referencing models.](Images/external-resources-1.png)

## What Are External Resources?

Modelica models can reference external files in several ways:

| Reference Type | Modelica Syntax | Example |
|----------------|----------------|---------|
| **LoadResource** | `Modelica.Utilities.Files.loadResource("modelica://MyLib/Resources/data.mat")` | Data files loaded at runtime |
| **URI Reference** | `modelica://MyLib/Resources/Images/logo.png` in documentation or Bitmap annotations | Images and documentation |
| **LoadSelector** | Parameters with `annotation(Dialog(loadSelector(...)))` | User-selectable file paths |
| **External Include** | `annotation(Include="#include \"myheader.h\"")` | C header files for external functions |
| **External Library** | `annotation(Library="mylib")` | Compiled libraries (`.lib`, `.dll`, `.so`) |
| **Include Directory** | `annotation(IncludeDirectory="modelica://MyLib/Resources/Include")` | Directory of C header files |
| **Library Directory** | `annotation(LibraryDirectory="modelica://MyLib/Resources/Library")` | Directory of compiled libraries |
| **Source Directory** | `annotation(SourceDirectory="modelica://MyLib/Resources/Source")` | Directory of C/Fortran source files |

MLQT automatically scans all loaded models and extracts these references, resolving `modelica://` URIs to actual file paths on disk.

The tab shows the references **your own code** makes. A [reference library](settings-reference.md#reference-libraries), a repository marked **Reference only**, and an encrypted library are left out: their missing files and absolute paths are not yours to fix, and `MLQT.Resource.Missing` does not report them either. A reference from your code *into* one of them is yours, and is shown.

### What Is NOT Detected

MLQT does not extract or track the following as external resources:

- **Website URLs** (`http://`, `https://`) in documentation HTML or string annotations — these are web links, not file dependencies
- **Email links** (`mailto:`) in documentation — these are contact references, not resources
- **Modelica model references** (`modelica://Modelica.Blocks.Continuous`) — `modelica://` URIs that point to other models (without a file extension or path separator) are model cross-references, not file resources. These can be validated separately using the **Validate modelica:// model references** style rule in repository settings.

Only `modelica://` URIs that include a path separator (`/`) and a file extension are treated as resource references. For example, `modelica://Modelica/Resources/Images/logo.png` is extracted as a resource, but `modelica://Modelica.Blocks.Continuous` is recognized as a model reference and ignored.

### How Paths Are Resolved

MLQT resolves extracted resource paths to absolute file system locations using the following strategies:

| Path Type | Resolution |
|-----------|------------|
| **`modelica://` URIs** | The library name is extracted from the URI and matched to loaded libraries. Sub-package components are resolved to subdirectories. For example, `modelica://Modelica.Blocks/Resources/data.mat` resolves to `{ModelicaRoot}/Blocks/Resources/data.mat` |
| **Relative paths** | Resolved relative to the directory containing the Modelica source file |
| **Absolute paths** | Used as-is, but flagged as non-portable |
| **Library names** | Searched across platform directories (`win32`, `win64`, `linux64`, `darwin64`, etc.) and compiler variants (`vs2022`, `gcc`, `clang`, etc.), with common library prefixes and extensions |
| **`#include` directives** | Header filenames are searched in the annotated IncludeDirectory, or the default `Resources/Include` subdirectory. A header the compiler supplies rather than the library is not tracked when it is not found there — `#include <stdio.h>` is not a missing file. Angle brackets are what say so, following C's own rule that `<name>` is on the compiler's search path and `"name"` is the project's own; a short list of standard header names covers libraries that write `#include "math.h"`. A bracketed header that *is* present under `Resources/Include` is still tracked, since `IncludeDirectory` works like a `-I` path |

## Layout

The External Resources view is split into two panels:

- **Left panel** — A directory tree showing all referenced resources organized by their file system location
- **Right panel** — Details about the selected resource, including which models reference it

Drag the divider between them to give the tree more width; a path too long for the panel can be scrolled sideways. With no resources found at all, the view says "No external resources detected".

If the loaded libraries hold more models than the **Defer analysis threshold** (see [ui-customization.md](ui-customization.md#startup-analysis)), MLQT defers this analysis at startup, and the view instead says that external resource analysis has not been run yet and offers **Run External Resource Analysis Now**.

## File Type Filters

At the top of the view, a row of filter chips headed **Filter by type:** lets you control which types of files are shown in the tree. Click a chip to toggle its filter on or off.

| Filter | File Extensions | Default |
|--------|----------------|---------|
| **Data Files** | `.mat`, `.csv`, `.txt`, `.dat`, `.json`, `.xml`, `.sdf`, `.hdf`, `.h5` | On |
| **C/C++** | `.c`, `.cpp`, `.h`, `.hpp` | On |
| **Libs** | `.lib`, `.dll`, `.a`, `.so` | On |
| **Images** | `.png`, `.jpg`, `.jpeg`, `.gif`, `.bmp`, `.svg`, `.ico`, `.tiff`, `.webp` | Off |
| **Documentation** | `.pdf`, `.html`, `.htm`, `.doc`, `.docx`, `.md` | Off |
| **All** | Every file, whatever its type — including extensions none of the other chips list. Selecting it shows everything, whichever other chips are selected | Off |

Hover over any other filter chip to see the exact file extensions it covers.

Only files matching at least one active filter are shown. Directories that contain no matching files are automatically hidden.

## Warning Filters

Next to the file type filters, a separate set of chips headed **Warnings:** lets you quickly find resources with problems. Each chip shows how many resources it will show, e.g. "Missing (2)" — a resource is counted once however many models reference it.

| Filter | What It Shows |
|--------|---------------|
| **Missing** | Resources where the file or directory does not exist on disk: a file a reference resolves to, or a directory an `IncludeDirectory`, `LibraryDirectory` or `SourceDirectory` annotation names. A `modelica://` URI into a library that is not loaded is not here, since MLQT cannot tell where it would be (see [References MLQT cannot resolve](#references-mlqt-cannot-resolve)). |
| **Absolute Paths** | Resources referenced using non-portable absolute paths (e.g., `C:\Data\file.mat`) instead of `modelica://` URIs. These will break when the library is used on a different machine. |

When a warning filter is active it decides on its own what is shown, and the file type filters are set aside: selecting "Missing" shows everything that is missing, whatever kind of file it is. That is deliberate — the file type filters cover only data, C code and libraries by default, so combining the two used to hide missing images, documents and anything with an unusual extension while the chip went on counting them.

When no warning filters are selected, all resources are shown (subject to file type filters).

## Resource Tree

The left panel shows a directory tree rooted at the common parent directory of all referenced resources. The tree uses lazy loading — directories are expanded on demand.

### Icons and Colors

The tree uses different icons and colors to convey information at a glance:

| Icon | Color | Meaning |
|------|-------|---------|
| **Folder** | Yellow/orange | Regular directory containing referenced resources |
| **Code** | Blue (Primary) | **Include Directory** — annotated as containing C header files |
| **LibraryBooks** | Purple (Secondary) | **Library Directory** — annotated as containing compiled libraries |
| **DataObject** | Teal (Tertiary) | **Source Directory** — annotated as containing C/Fortran source code |
| **File** | Default | A regular referenced resource file |
| **Warning triangle** | Red (Error) | A file or path that could not be found on disk |
| **Image** | Blue (Info) | An image file (`.png`, `.jpg`, etc.) |

### Reference Counts

Files and annotated directories show a count in parentheses after their name, indicating how many models reference that resource. For example, `data.mat (3)` means three models reference that file.

Regular (non-annotated) directories do not show a count.

### References MLQT cannot resolve

A `modelica://` URI names a library, and MLQT can only say where it points when that library is
loaded. One into a library that is not loaded is **not shown at all**, rather than shown as missing:
whether the file exists says nothing about the library you are looking at, and a library that refers
to the Modelica Standard Library's resources would otherwise be all warnings until MSL was loaded.
Load the library it names (as a [reference library](settings-reference.md#reference-libraries) if you
do not work on it) and its references appear.

## Detail Panel

When you click on a file or annotated directory in the tree, the right panel shows detailed information:

### Resource Header

- **Name** — The file or directory name
- **Full path** — The complete path on disk
- **Annotation type chip** (directories only) — A colored chip indicating the directory type: "Include Directory (C headers)", "Library Directory (compiled libs)", or "Source Directory (C/Fortran)"
- **Warning alert** (if applicable) — An orange warning box if the file is missing, the directory does not exist, or the path uses an absolute reference

![Screenshot: The detail panel showing a selected resource file with its name as a subtitle, full path in smaller text below, and a warning alert saying "File not found" in orange.](Images/external-resources-2.png)

![Screenshot: The detail panel showing a selected annotated directory with its name, full path, and a colored chip reading "Include Directory (C headers)" in blue.](Images/external-resources-3.png)

### Referencing Models Table

Below the resource header, headed "Referenced by N model(s):", a table lists every model that references the selected resource (or "No models reference this resource." when there are none):

| Column | Description |
|--------|-------------|
| **Model** | The fully qualified Modelica path of the model that references this resource |
| **Reference Type** | How the model references the resource — `LoadResource`, `LoadResourceParameter` (a parameter whose default value is a `loadResource()` call), `UriReference`, `LoadSelector`, `ExternalInclude`, `ExternalLibrary`, `ExternalIncludeDirectory`, `ExternalLibraryDirectory`, or `ExternalSourceDirectory` |

Click on a row in this table to navigate to that model — the Code Review tab will show the model's code, and the left panel tree will scroll to and highlight the model.

### Clicking Regular Directories

Clicking on a regular (non-annotated) directory in the tree does nothing in the detail panel — it simply shows the "Select a resource to see which models reference it." placeholder. Only files and annotated directories have detail information.

## Interpreting Warnings

Warnings in the External Resources view help identify potential problems:

| Warning | Meaning | Action |
|---------|---------|--------|
| **File not found** | The referenced file does not exist at the resolved path | Check if the file was deleted, moved, or never committed to the repository |
| **Directory not found** | An annotated directory (Include, Library, or Source) does not exist | The external function annotations may reference a directory that needs to be created or populated |
| **Absolute path is not portable: <path>** | The resource is referenced using an absolute path rather than a `modelica://` URI | Absolute paths break portability — consider converting to a `modelica://` URI |

A reference is warned about on the class that writes it. A package stored in one file contains the
source of the classes nested in it, but a reference written in `Lib.Components.Reader` is
`Lib.Components.Reader`'s, not the package's.

### When a file changes on disk

MLQT watches the folders your resources are in. Add, delete or restore a referenced file outside MLQT
and the **Refresh** button above the library tree counts it, with a badge and a tooltip such as
"1 resource file changed", the same way it counts a changed `.mo` file. Click it and the classes that
reference the file are checked again, so this page and the findings list catch up together.

A missing file is watched for too, from the nearest folder above it that exists, so restoring a whole
folder — `Resources/Data` with its files — is noticed as well as restoring one file. So is an
`IncludeDirectory`, `LibraryDirectory` or `SourceDirectory` folder coming and going. With the
missing-resources check on, this happens whether or not you have opened this page.

One case still needs a project reload: a reference to a folder that was missing when the project
was loaded is treated as a file, so restoring the folder does not clear its warning, and a restored
include or library folder is shown without its files.

## Reporting these as findings

The same two problems can be reported by the checks, so that `mlqt check` and a CI build see them
and not only this page: switch on **`MLQT.Resource.Missing`** and **`MLQT.Resource.AbsolutePath`** in
the **Static analysis** section of the repository's settings (category *Resources*). Both are off
unless you switch them on. They decide what is a problem exactly as this page does, so the findings
and the warnings here always agree. See [Static Analysis Rules](settings-reference.md#static-analysis-rules).

## Practical Use Cases

### Auditing External Dependencies

1. Load your library and switch to the External Resources tab
2. Enable all file type filters to see everything
3. Review the tree to understand what external files your library depends on
4. Check for warnings — especially missing files that could cause runtime errors

### Preparing for Library Distribution

1. Review all resources to ensure nothing is missing
2. Check for absolute path references that would break on other machines
3. Verify that Include and Library directories contain the expected files
4. Ensure all data files are committed to version control

### Understanding External Function Dependencies

1. Filter to show only **C/C++** and **Libs** types
2. Look for annotated directories (Include, Library, Source) to understand the C compilation requirements
3. Click on each directory to see which models declare external functions using those resources
4. Verify that header files, source files, and compiled libraries are all present

### Finding Where a Resource Is Used

1. Navigate to the resource file in the tree
2. Click it to see all referencing models in the detail panel
3. Click a model name to jump to its code and review how it uses the resource
