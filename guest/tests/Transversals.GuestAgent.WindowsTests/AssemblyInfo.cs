// Each test hosts its own top-level window and walks the desktop through UI Automation.
// Run them one at a time so focus, foreground, and desktop enumeration stay deterministic.
[assembly: CollectionBehavior(DisableTestParallelization = true)]
