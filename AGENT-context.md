# CLAUDE.md - INHEIF VDP PDF Connect

## Project Context
- **Project**: SHEETBUILDER
- **Domain**: Label production automation, VDP workflows
- **Risk Level**: High - errors result in misprinted labels and real costs

## Tech Stack

### Languages (Dual Stack)
| Language | Package Manager | Use Case |
|----------|-----------------|----------|

| **C#** | NuGet / .NET CLI | High-performance PDF generation, label production |

### Key Libraries
- **PDF (C#)**: iText - production-grade speed for VDP
- **Database**: MSSQL / PostgreSQL (check project)

### IDE Context
- Claude Code, Codex, Rider/Visual Studio (C#)

### When to Use What
- **C# + iText**: High-volume label generation, performance-critical PDF work


## Critical Rules

### 1. Verify Before Implementing
- **Check existing code** before writing new functions - reuse what exists
- **Trace call chains** before changing function signatures
- **Search the codebase** for similar patterns before creating new ones
- Never assume - verify file paths, function names, and data structures exist

### 2. Production Code Standards
- **Error handling**: All external calls (API, file I/O, database) must have proper exception handling
- **Input validation**: Validate all user/external inputs before processing
- **Logging**: Add meaningful log statements for debugging production issues
- **No secrets in code**: Use environment variables or config files

### 3. Change Impact Awareness
- Changing a function signature? Check and update ALL callers
- Removing code? Verify nothing depends on it first
- Adding dependencies? Justify why existing tools can't solve it

### 4. Clean As You Go
- Remove obsolete code immediately when refactoring
- No commented-out code blocks left behind
- No backwards compatibility unless explicitly requested

### 5. VDP/Label Production Specifics
- PDF output must be print-ready (correct dimensions, bleed, color space)
- Sequential numbering must be gap-free and verifiable
- Barcode generation must be validated against standards
- File naming conventions must match production workflow requirements

### 6. PDF Generation Guidelines

**C# / iText (high-volume production):**
- Dispose PDF objects properly (use `using` statements)
- Reuse `PdfFont` objects - don't recreate per page/label
- Use `PdfWriter` with `SmartMode` for optimized output
- Memory management matters at scale - watch for leaks in batch processing
- Keep PDF operations in dedicated service classes

**Python / ReportLab (prototyping, lighter tasks):**
- Use `canvas.save()` to finalize - don't forget this
- Close file handles properly
- For batch work, consider calling C# service instead

## Workflow

### Before Coding
1. Understand the full requirement - ask if unclear
2. Search codebase for existing patterns and utilities
3. Identify what files will be touched
4. Consider what could break

### During Coding
1. Follow existing project conventions
2. Add error handling for failure cases
3. Keep functions focused (single responsibility)
4. Write self-documenting code (clear names > comments)

### After Coding
1. Verify syntax (build/lint the project, check for warnings)
2. Trace through the logic manually
3. Consider edge cases
4. Check for leftover debug code

### C# Conventions
- Use async/await for I/O operations
- Prefer dependency injection over static classes
- Use nullable reference types (`?`) appropriately
- Follow .NET naming conventions (PascalCase for public, _camelCase for private fields)

### Python Conventions
- Use type hints for function signatures
- Prefer `pathlib.Path` over string paths
- Use `async`/`await` for I/O where appropriate
- Follow PEP 8 naming (snake_case for functions/variables, PascalCase for classes)
- Use `uv` for dependency management (ask if project uses pip)

## Code Quality Expectations

### This Code Should Work
Use cautious language ("this should work", "this appears correct") unless:
- Code has been tested with multiple test cases
- Edge cases have been considered
- User has confirmed testing is complete
- User has stated code is "production ready"

### Suggest Testing Steps
Always recommend:
- What to test manually
- Potential edge cases to verify
- Integration points to check

## Git Workflow

### Branch Strategy
```
main (production) ← staging (integration) ← feature/branch-name
```

### Commit Messages
```
type: short description

- Detail 1
- Detail 2
```
Types: feat, fix, refactor, docs, chore

### Before PR
- All tests pass
- No debug code left
- Changes are focused (single purpose per PR)

## Project-Specific Notes
<!-- Add project-specific conventions, gotchas, or requirements here -->

---
*Keep this file updated as the project evolves.*