# Contributing to ZoneTree.Sql

Thank you for considering contributing to ZoneTree.Sql! To ensure a smooth collaboration, please take a moment to review the guidelines below.

## Before You Start

Before making any changes, please discuss the proposed modifications via an issue, email, or any other communication method with the repository owners. This helps ensure that your efforts align with the project's goals and avoids unnecessary work.

Please also familiarize yourself with our [Code of Conduct](CODE_OF_CONDUCT.md) and adhere to it in all interactions related to the project.

[docs/plan.md](../docs/plan.md) holds the goals and the roadmap, [docs/design.md](../docs/design.md) the technical design, and [docs/perf.md](../docs/perf.md) the measured performance.

## Building

ZoneTree.Sql uses ZoneTree engine APIs that no ZoneTree release has yet, so it builds against ZoneTree's source: clone [ZoneTree](https://github.com/ZoneTree/ZoneTree) next to this repository, on the branch the [CI workflow](workflows/dotnet.yml) names in `ZONETREE_REF`. Then `dotnet build -c Release` and `dotnet test -c Release` run from the repository root.

## Contribution Guidelines

1. **KISS Principle**: The [KISS](https://en.wikipedia.org/wiki/KISS_principle) (Keep It Simple, Stupid) principle is fundamental. Ensure that your contributions are straightforward and do not add unnecessary complexity.

2. **SQL Semantics**: ZoneTree.Sql speaks SQLite's SQL with strict types. Where SQLite's behavior does not come from dynamic typing, match it; where it does, follow SQLite `STRICT` tables; where neither defines it, follow the SQL standard, with PostgreSQL as the reference. Every difference from SQLite is listed in [docs/differences.md](../docs/differences.md) with a test.

3. **Unit Testing**: Every contribution should be accompanied by unit tests that thoroughly cover the new or modified functionality, including edge cases. Changes to queries should also pass SQLite's sqllogictest corpus: `python3 scripts/fetch-slt-corpus.py all` fetches it into `tests/corpus/`, and `dotnet run -c Release --project tools/ZoneTree.Sql.Slt -- tests/corpus --quiet` runs it.

4. **Performance**: ZoneTree.Sql aims to be faster than SQLite, and performance is critical. When submitting a change that may affect performance, include results from `benchmarks/ZoneTree.Sql.Benchmarks` before and after it.

5. **Minimizing Dependencies**: The shipped package depends on the ZoneTree package and nothing else. Tests and benchmarks may use NUnit, BenchmarkDotNet, Microsoft.Data.Sqlite and Dapper. If your contribution requires a new dependency, it must be justified; please discuss it with the maintainers before proceeding.

6. **License Agreement**: By contributing to ZoneTree.Sql, you agree that your changes will be included under the [MIT license](../LICENSE). This agreement is permanent and cannot be revoked.

7. **Respect Third-Party Licenses**: Ensure that your contributions do not violate any third-party licenses. Do not copy code from other open-source or commercial software without including the necessary LICENSE and copyright notices.

8. **Open to Feedback**: The contribution rules are subject to change based on community feedback and project needs. If you have suggestions or concerns, please share them in the discussion page or via an issue.

Thank you for helping to make ZoneTree.Sql better!
