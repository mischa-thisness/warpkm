//go:build !windows

package main

// attachParentConsole is a no-op outside Windows: every build there is a console program.
func attachParentConsole() {}
