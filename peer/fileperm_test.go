package main

import (
	"os"
	"path/filepath"
	"runtime"
	"testing"
)

// config.json and config.json.bak hold the remote token and PairingSecret, so
// they are 0600 in a 0700 directory, even when an older writer left 0644 files
// behind (SEC-19).
func TestConfigFilesArePrivate(t *testing.T) {
	if runtime.GOOS == "windows" {
		t.Skip("POSIX permission bits")
	}
	dir := filepath.Join(t.TempDir(), "warpkm")
	path := filepath.Join(dir, "config.json")
	if err := saveWarpPeerConfig(path, defaultWarpPeerConfig()); err != nil {
		t.Fatal(err)
	}
	if err := os.WriteFile(path+".bak", []byte("{}"), 0644); err != nil {
		t.Fatal(err)
	}
	if err := os.Chmod(path, 0644); err != nil {
		t.Fatal(err)
	}
	if err := saveWarpPeerConfig(path, defaultWarpPeerConfig()); err != nil {
		t.Fatal(err)
	}
	for _, p := range []string{path, path + ".bak"} {
		st, err := os.Stat(p)
		if err != nil {
			t.Fatal(err)
		}
		if st.Mode().Perm() != 0600 {
			t.Errorf("%s mode = %v, want 0600", filepath.Base(p), st.Mode().Perm())
		}
	}
	st, err := os.Stat(dir)
	if err != nil {
		t.Fatal(err)
	}
	if st.Mode().Perm() != 0700 {
		t.Errorf("config dir mode = %v, want 0700", st.Mode().Perm())
	}
}
