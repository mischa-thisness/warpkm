module github.com/mischa-thisness/warpkm/peer

// Minimum Go release. Keep it on a release the Go team still supports (the two newest
// minors). There is deliberately no patch version and no `toolchain` line: CI reads this
// file (setup-go `go-version-file`) and so always builds with the newest 1.26.x patch.
go 1.26
