; Unshipped analyzer release
; https://github.com/dotnet/roslyn/blob/main/src/RoslynAnalyzers/Microsoft.CodeAnalysis.Analyzers/ReleaseTrackingAnalyzers.Help.md

### New Rules

Rule ID | Category | Severity | Notes
--------|----------|----------|-------
GNISSEL000 | Gnissel | Error | The source generator failed
GNISSEL001 | Gnissel | Error | Mappers class must be partial
GNISSEL002 | Gnissel | Error | Recursive types cannot be mapped
GNISSEL003 | Gnissel | Error | Mapped types have the same name
GNISSEL004 | Gnissel | Error | Abstract types need a custom reader
GNISSEL005 | Gnissel | Info | Query type is a type parameter
GNISSEL006 | Gnissel | Warning | Query type is not accessible from a mappers class
GNISSEL100 | Gnissel | Warning | Query is never executed
GNISSEL101 | Gnissel | Warning | SQL text is sent as a parameter
