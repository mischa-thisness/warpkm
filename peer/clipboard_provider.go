package main

import "strings"

// providerOwnerPackage returns the package that serves the content provider authority in
// `dumpsys package providers` output, or "" when the authority is not listed or the output is not
// in the expected form. The Android daemon uses it to check, before it hands clipboard text to the
// third-party clipboard provider, which app would receive the text (SEC-18). Android refuses to
// install a second app that declares an authority already in use, so the owner is unique. Lives
// outside android_uhid.go so the parser is tested on every platform.
//
// The section it reads looks like:
//
//	ContentProvider Authorities:
//	  [com.example.authority]:
//	    Provider{1a2b3c4 com.example.app/.SomeProvider}
//	      applicationInfo=ApplicationInfo{5d6e7f8 com.example.app}
func providerOwnerPackage(dump, authority string) string {
	if authority == "" {
		return ""
	}
	header := "[" + authority + "]:"
	lines := strings.Split(dump, "\n")
	for i, line := range lines {
		if strings.TrimSpace(line) != header {
			continue
		}
		for _, next := range lines[i+1:] {
			t := strings.TrimSpace(next)
			if t == "" {
				continue
			}
			if !strings.HasPrefix(t, "Provider{") || !strings.HasSuffix(t, "}") {
				return ""
			}
			fields := strings.Fields(strings.TrimSuffix(strings.TrimPrefix(t, "Provider{"), "}"))
			if len(fields) < 2 {
				return ""
			}
			pkg, _, ok := strings.Cut(fields[1], "/")
			if !ok {
				return ""
			}
			return pkg
		}
		return ""
	}
	return ""
}
