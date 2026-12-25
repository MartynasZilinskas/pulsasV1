---
name: csharp-development
description: Use when writing, refactoring, reviewing, or testing C# in Pulsas.
---

Follow the C# decisions in the root `AGENTS.md`.

- Separate decisions from effects. Pass observed values into pure
  transformations. Keep writes, logging, and other effects out of projections
  that may run more than once.
- Model mutually exclusive states as distinct cases. Give each case its
  required data instead of coordinating flags and nullable fields.
- When composing Funcky values, turn an empty `Option` into a specific `Either`
  failure only where the operation requires the missing value. Preserve the
  failure reason until the caller can act on it.
- Pass the caller's cancellation token through cancellable operations,
  including waits and async enumeration. Never translate cancellation into
  absence or rejection.
- Scope owned resources with `using` or `await using`. Finish dependent work
  before disposal. Do not return deferred results that depend on a disposed
  resource.
- Test through the operation's public contract. Assert both the outcome and
  observable effects. Where applicable, distinguish rejection from a successful
  no-op even when neither changes stored state.
