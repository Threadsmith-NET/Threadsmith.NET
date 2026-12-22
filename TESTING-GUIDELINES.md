# Testing Guidelines

## Solution Test Projects
- **No additional test projects without explicit user approval:** For `src/Threadsmith.sln`, organize tests in the existing test projects under the `Tests` solution folder. Do not create or add another test project without explicit user approval.

## Speed & Isolation First
- **Default to pure unit tests:** Test business logic, mapping, validation, and state transitions using plain C# classes with zero I/O, zero DI container startup, and zero network/disk access. Each unit test must execute in under 50ms.
- **Ban heavy hosts by default:** Do NOT use `WebApplicationFactory`, `TestServer`, `Testcontainers`, or real database connections unless the task explicitly asks for an integration test.
- **Keep dependencies lightweight:** Mock or fake only external boundaries (HTTP clients, clocks via `TimeProvider`, file system, repositories). Do not mock internal domain classes or DTOs.
- **Strict runtime limit:** Every individual test, including each theory case and integration test, must finish in under 60 seconds. If a test cannot meet the limit after reworking it, remove it. Do not add a timeout or retries to make a slow test appear compliant.

## Volume & Signal
- **Write minimal, high-signal tests:** Add only the tests needed to prove the new behavior and critical boundary conditions. Do not generate exhaustive input permutations.
- **Use `[Theory]` sparingly:** Only use `[Theory]` / `[TestCase]` for genuinely distinct business branches—never to test 10 variations of the same valid input.
- **Never test the framework or compiler:** Do not write tests for nullability enforcement, auto-properties, simple constructors, DI registration wiring, or standard EF Core/ASP.NET Core behavior.

## Determinism & CI independence
- **Write deterministic tests (G-24).** Test outcomes must not depend on runner speed, arbitrary wall-clock budgets, sleeps, polling limits, or inherited production/SDK deadlines. Use observable completion, explicit barriers, test-runner cancellation, and controllable clocks for deadline behavior. Respect mutable-state ownership when taking snapshots; a queue acknowledgement is not proof that rendering or background work finished. Never fix flakes by increasing timeouts or retrying until green.
- **Review test fixtures for CI independence before running them.** Trace nested deadlines (including regex matching), shared resources, ambient machine configuration, and the exact producer/phase of completion events. Force competing completion orders with barriers. Keep functional semantics separate from timeout configuration and failure-handling tests; use scoped dependencies, never process-wide test switches. G-24 and `CONTRIBUTING.md` describe the required review and validation evidence.

## Workflow & Verification
- **Prefer focused tests during development:** Verify changed behavior with targeted tests, for example `dotnet test --project tests/<Project>/<Project>.csproj` — this solution runs on Microsoft.Testing.Platform, which does not accept the VSTest `--filter` option. Run broader checks when required by `PR-VALIDATION.md` or another applicable gate.
- **Refactor for testability over heavy setup:** If a method requires a full `DbContext` or `HttpContext` just to test a calculation or rule, extract the pure logic into a static or isolated method instead of building a heavy test fixture.
