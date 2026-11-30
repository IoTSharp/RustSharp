# P1 completion record

English | [简体中文](p1-completion_zh.md)

P1 is ✅ Complete. All 85 implementation leaves and P1-GATE.01 through P1-GATE.06 are closed for the frozen safe-core profile. Candidate `9d483a98141f4dcb6aa04232e7d5bfcb235ea554` and Git tree `aff5435fc90c29c8fa44a9bf69e2b1910f05abab` passed all eight jobs in [GitHub Actions run 46292548611, attempt 1](https://github.com/IoTSharp/RustSharp/actions/runs/46292548611).

| Gate | Accepted evidence |
| --- | --- |
| P1-GATE.01 | Both native reports bind 40 frozen requirements, 160 catalogue entries and 440 unique registered tests to the candidate. The two-host backend matrix passes all 24 required cells. |
| P1-GATE.02 | Per platform, the fixed 20-case ownership differential is covered by the passing 32-case expanded differential. NativeV5 executes 28 generated Drop cases with 26 exact rustc matches and two approved cleanup differences. All 28 Native AOT cases, seven callable checks and 30 original-PE ILVerify checks pass per platform. |
| P1-GATE.03 | Each platform passes 19 frozen source-package cases, 39 original-PE ILVerify checks, and CoreCLR and Native AOT execution. The production aggregate rehashes the retained source and backend files and runs the physical backend matrix validator. |
| P1-GATE.04 | Both Release builds have zero warnings and errors. Each platform passes 1,496/1,496 full regression tests, 32/32 expanded differential cases, 24/24 expanded platform cases and the 60/60 immutable baseline audit. The published suite aggregate passes 15/15. |
| P1-GATE.05 | The two native Windows/Linux x64 receipts, their transported Drop proofs, and the suite and production aggregates reconcile to the same pushed commit, Git tree and run attempt. |
| P1-GATE.06 | The bilingual roadmap and this record publish the accepted scope, frozen denominators, tool provenance, report hashes and cleanup evidence. |

The historical suites ran on both targets. Regression v1 passes 8/8, differential v2 passes 16/16, platform v1 passes 12/12 and regression v3 passes 26/26. Regression v2 retains 22 matches and two versioned changes in the original 24-case report. The same frozen pattern and capture sources are now accepted, and their v3 successor cases execute with outputs `7` and `3`. The current RustSharp and rustc executions establish the successor result.

Release and Native AOT use .NET SDK `10.0.404`, with .NET runtime `10.0.15`, rustc `1.98.0` and ILVerify `10.0.11`. The differential runner also records the installed SDK `11.0.100` from its standalone host probe. The compiler bytes are bound independently to the Release build from the candidate SHA.

The Release source snapshots and retained reports bind the clean candidate and recorded process and temporary-resource cleanup. [Machine-readable record](p1-completion.json) includes the 85 leaf bindings, manifest hashes, native job URLs and SHA-256 values of the downloaded reports and paired documents. The native run is the evidence for the candidate above. This record closes publication of that evidence.
