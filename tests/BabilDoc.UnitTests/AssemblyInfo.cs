using Xunit;

// Disable parallel test execution across test classes to isolate static sandbox and environment modifications
[assembly: CollectionBehavior(DisableTestParallelization = true)]
