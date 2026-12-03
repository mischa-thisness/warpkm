package main

import "testing"

func TestProviderOwnerPackage(t *testing.T) {
	dump := "ContentProvider Authorities:\n" +
		"  [com.example.other]:\n" +
		"    Provider{1111111 com.example.other/.OtherProvider}\n" +
		"      applicationInfo=ApplicationInfo{2222222 com.example.other}\n" +
		"  [com.droidrun.portal]:\n" +
		"    Provider{3333333 com.droidrun.portal/.ContentProvider}\n" +
		"      applicationInfo=ApplicationInfo{4444444 com.droidrun.portal}\n" +
		"\n" +
		"Registered ContentProviders:\n" +
		"  com.droidrun.portal/.ContentProvider:\n" +
		"    Provider{3333333 com.droidrun.portal/.ContentProvider}\n"
	if got := providerOwnerPackage(dump, "com.droidrun.portal"); got != "com.droidrun.portal" {
		t.Errorf("owner = %q, want com.droidrun.portal", got)
	}
	if got := providerOwnerPackage(dump, "com.example.other"); got != "com.example.other" {
		t.Errorf("owner = %q, want com.example.other", got)
	}

	// Another app serving the same authority is reported as that app.
	hostile := "ContentProvider Authorities:\r\n" +
		"  [com.droidrun.portal]:\r\n" +
		"    Provider{5555555 com.example.hostile/.Grabber}\r\n"
	if got := providerOwnerPackage(hostile, "com.droidrun.portal"); got != "com.example.hostile" {
		t.Errorf("owner = %q, want com.example.hostile", got)
	}

	for name, d := range map[string]string{
		"not listed":   "ContentProvider Authorities:\n  [com.example.other]:\n    Provider{1 com.example.other/.P}\n",
		"empty":        "",
		"unexpected":   "  [com.droidrun.portal]:\n    something else\n",
		"no component": "  [com.droidrun.portal]:\n    Provider{1}\n",
		"no slash":     "  [com.droidrun.portal]:\n    Provider{1 com.droidrun.portal}\n",
	} {
		if got := providerOwnerPackage(d, "com.droidrun.portal"); got != "" {
			t.Errorf("%s: owner = %q, want \"\"", name, got)
		}
	}
	if got := providerOwnerPackage(dump, ""); got != "" {
		t.Errorf("empty authority: owner = %q, want \"\"", got)
	}
}
