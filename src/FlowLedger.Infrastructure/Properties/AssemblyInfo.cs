using System.Runtime.CompilerServices;

// Allow Infrastructure integration tests to access internal types.
[assembly: InternalsVisibleTo("FlowLedger.Infrastructure.Tests")]
[assembly: InternalsVisibleTo("FlowLedger.Worker.Tests")]
// The Api host's one-shot --directory-populate command drives the internal DirectoryPopulator (ADR 0023 P2).
[assembly: InternalsVisibleTo("FlowLedger.Api")]
// The Api tests drive the real Stripe adapter with signed fixtures (ADR 0024 B2).
[assembly: InternalsVisibleTo("FlowLedger.Api.Tests")]
