using Xunit;

// A few tests change process-wide environment variables or use the Windows
// clipboard-free DPAPI test account. Keep the suite deterministic.
[assembly: CollectionBehavior(DisableTestParallelization = true)]
