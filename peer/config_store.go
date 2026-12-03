package main

// Reading and writing the shared config.json under the rules in docs/config.md:
// an unreadable file is never overwritten, keys this daemon does not model survive a save,
// unknown enum values fall back per key, writers hold config.json.lock and keep config.json.bak.

import (
	"bytes"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"log"
	"os"
	"path/filepath"
	"strings"
	"sync"
	"time"
)

// configVersion is the config.json schema version this build writes (config/schema.json).
const configVersion = 1

const (
	configLockWait  = 2 * time.Second
	configLockStale = 10 * time.Second
)

// errConfigUnreadable marks a save refused because config.json on disk could not be read.
var errConfigUnreadable = errors.New("config.json could not be read")

// Allowed enum spellings, in their canonical (written) form.
var (
	cfgRoles         = []string{"Dual", "Host", "Client"}
	cfgTransports    = []string{"Auto", "Usb4", "Lan", "Tailscale", "UsbHid"}
	cfgEdges         = []string{"Left", "Right", "Top", "Bottom"}
	cfgOptionalEdges = []string{"Off", "Left", "Right", "Top", "Bottom"}
)

var (
	configLogMu   sync.Mutex
	configLastLog string
)

// logConfigOnce logs msg unless it is the message logged last, so a config.json problem is
// reported once instead of on every MCP request that reloads the file.
func logConfigOnce(msg string) {
	configLogMu.Lock()
	defer configLogMu.Unlock()
	if msg == configLastLog {
		return
	}
	configLastLog = msg
	if msg != "" {
		log.Printf("[config] %s", msg)
	}
}

// canonicalEnum returns the allowed spelling that matches v case-insensitively.
func canonicalEnum(v string, allowed []string) (string, bool) {
	v = strings.TrimSpace(v)
	for _, a := range allowed {
		if strings.EqualFold(v, a) {
			return a, true
		}
	}
	return "", false
}

// canonicalTransportArg also accepts the "ts" shorthand that the MCP tools have always taken.
func canonicalTransportArg(v string) (string, bool) {
	if strings.EqualFold(strings.TrimSpace(v), "ts") {
		return "Tailscale", true
	}
	return canonicalEnum(v, cfgTransports)
}

func lowerAll(vals []string) []string {
	out := make([]string, len(vals))
	for i, v := range vals {
		out[i] = strings.ToLower(v)
	}
	return out
}

// normalizeEnums rewrites enum keys to their canonical spelling. Unknown values fall back to the
// default for that key and are returned as warnings; they never make the file unreadable.
func (c *warpPeerConfig) normalizeEnums(def warpPeerConfig) []string {
	var warn []string
	fix := func(name string, field *string, allowed []string, dflt string) {
		if strings.TrimSpace(*field) == "" {
			*field = dflt
			return
		}
		if v, ok := canonicalEnum(*field, allowed); ok {
			*field = v
			return
		}
		warn = append(warn, fmt.Sprintf("%s has unknown value %q; using %q", name, *field, dflt))
		*field = dflt
	}
	fix("Role", &c.Role, cfgRoles, def.Role)
	fix("Transport", &c.Transport, cfgTransports, def.Transport)
	fix("CrossingEdge", &c.CrossingEdge, cfgEdges, def.CrossingEdge)
	fix("PixelEdge", &c.PixelEdge, cfgOptionalEdges, def.PixelEdge)
	for i := range c.ExtraPeers {
		e := &c.ExtraPeers[i]
		fix(fmt.Sprintf("ExtraPeers[%d].Edge", i), &e.Edge, cfgOptionalEdges, "Off")
		e.Edge = strings.ToLower(e.Edge)
	}
	return warn
}

// decodeWarpPeerConfig parses raw over cfg. It fails when raw is not a JSON object or a known key
// has the wrong JSON type; enum problems only produce warnings.
func decodeWarpPeerConfig(raw []byte, cfg *warpPeerConfig) ([]string, error) {
	obj, err := parseOrderedObject(raw)
	if err != nil {
		return nil, err
	}
	def := *cfg
	if err := json.Unmarshal(raw, cfg); err != nil {
		return nil, err
	}
	var warn []string
	if v, ok := obj.get("config_version"); ok {
		var n int
		if json.Unmarshal(v, &n) == nil && n > configVersion {
			warn = append(warn, fmt.Sprintf("config_version %d is newer than this build (%d); unknown keys are kept as they are", n, configVersion))
		}
	}
	warn = append(warn, cfg.normalizeEnums(def)...)
	return warn, nil
}

// loadWarpPeerConfigErr reads path. A missing file yields defaults and no error. An unreadable
// file yields defaults and the reason.
func loadWarpPeerConfigErr(path string) (warpPeerConfig, []string, error) {
	cfg := defaultWarpPeerConfig()
	raw, err := os.ReadFile(path)
	if err != nil {
		if errors.Is(err, os.ErrNotExist) {
			return finishWarpPeerConfig(cfg), nil, nil
		}
		return finishWarpPeerConfig(cfg), nil, err
	}
	warn, err := decodeWarpPeerConfig(raw, &cfg)
	if err != nil {
		return finishWarpPeerConfig(defaultWarpPeerConfig()), nil, err
	}
	return finishWarpPeerConfig(cfg), warn, nil
}

// loadWarpPeerConfig returns the config at path, or defaults when it is missing or unreadable.
// Problems are logged once; saveWarpPeerConfig refuses to write over an unreadable file.
func loadWarpPeerConfig(path string) warpPeerConfig {
	cfg, warn, err := loadWarpPeerConfigErr(path)
	switch {
	case err != nil:
		logConfigOnce(fmt.Sprintf("%s could not be read (%v); running on defaults, nothing is saved until it is fixed", path, err))
	case len(warn) > 0:
		logConfigOnce(path + ": " + strings.Join(warn, "; "))
	default:
		logConfigOnce("")
	}
	return cfg
}

func finishWarpPeerConfig(cfg warpPeerConfig) warpPeerConfig {
	if cfg.AgentMcpEnabled == nil {
		cfg.AgentMcpEnabled = boolPtr(true)
	}
	if cfg.AgentMcpPort <= 0 || cfg.AgentMcpPort > 65535 {
		cfg.AgentMcpPort = mcpDefaultPort
	}
	if cfg.LocalName == "" {
		h, _ := os.Hostname()
		if h == "" {
			h = "warpkm-peer"
		}
		cfg.LocalName = h
	}
	if cfg.PrimaryPeerName == "" {
		cfg.PrimaryPeerName = "studio-mac"
	}
	if cfg.PixelPeerName == "" {
		cfg.PixelPeerName = "phone-peer"
	}
	if cfg.ExtraPeers == nil {
		cfg.ExtraPeers = []extraPeerCfg{}
	}
	return cfg
}

// saveWarpPeerConfig writes cfg into the file at path. It re-reads the file under the lock and
// replaces only the keys warpPeerConfig models, so other keys (Bindings, keys from newer
// releases) survive. It refuses, with an error wrapping errConfigUnreadable, when the file on
// disk cannot be read, and leaves the file unchanged.
func saveWarpPeerConfig(path string, cfg warpPeerConfig) error {
	if err := os.MkdirAll(filepath.Dir(path), 0700); err != nil {
		return err
	}
	unlock, err := lockConfigFile(path)
	if err != nil {
		return err
	}
	defer unlock()

	oursRaw, err := json.Marshal(cfg)
	if err != nil {
		return err
	}
	ours, err := parseOrderedObject(oursRaw)
	if err != nil {
		return err
	}

	prev, err := os.ReadFile(path)
	exists := err == nil
	if err != nil && !errors.Is(err, os.ErrNotExist) {
		return err
	}
	merged := &orderedObject{}
	if exists {
		probe := defaultWarpPeerConfig()
		if _, err := decodeWarpPeerConfig(prev, &probe); err != nil {
			e := fmt.Errorf("%w (%s: %v); it was left unchanged and this change was not saved", errConfigUnreadable, path, err)
			logConfigOnce(e.Error())
			return e
		}
		if merged, err = parseOrderedObject(prev); err != nil {
			return err
		}
	}
	for _, m := range ours.members {
		merged.set(m.Key, m.Value)
	}
	if _, ok := merged.get("config_version"); !ok {
		merged.set("config_version", json.RawMessage(fmt.Sprint(configVersion)))
	}
	data, err := merged.marshalIndent()
	if err != nil {
		return err
	}
	if exists {
		if err := writePrivateFile(path+".bak", prev); err != nil {
			return err
		}
	}
	tmp := path + ".tmp"
	if err := writePrivateFile(tmp, data); err != nil {
		return err
	}
	return os.Rename(tmp, path)
}

// writePrivateFile writes data to a fresh 0600 file (SEC-19). config.json and its
// .bak hold agent_remote_token and PairingSecret; an existing file is removed
// first so permissions an older writer left behind are not kept.
func writePrivateFile(path string, data []byte) error {
	if err := os.Remove(path); err != nil && !errors.Is(err, os.ErrNotExist) {
		return err
	}
	f, err := os.OpenFile(path, os.O_WRONLY|os.O_CREATE|os.O_EXCL, 0600)
	if err != nil {
		return err
	}
	if _, err := f.Write(data); err != nil {
		_ = f.Close()
		return err
	}
	return f.Close()
}

// lockConfigFile takes config.json.lock, shared with the other WarpKM writers.
func lockConfigFile(path string) (func(), error) {
	lockPath := path + ".lock"
	deadline := time.Now().Add(configLockWait)
	for {
		f, err := os.OpenFile(lockPath, os.O_CREATE|os.O_EXCL|os.O_WRONLY, 0600)
		if err == nil {
			_, _ = fmt.Fprintf(f, "%d\n", os.Getpid())
			_ = f.Close()
			return func() { _ = os.Remove(lockPath) }, nil
		}
		if !errors.Is(err, os.ErrExist) && !errors.Is(err, os.ErrPermission) {
			return nil, err
		}
		if st, serr := os.Stat(lockPath); serr == nil && time.Since(st.ModTime()) > configLockStale {
			_ = os.Remove(lockPath)
			continue
		}
		if time.Now().After(deadline) {
			return nil, fmt.Errorf("%s is held by another writer", lockPath)
		}
		time.Sleep(50 * time.Millisecond)
	}
}

// orderedObject is a JSON object that keeps its key order and raw values, so a save rewrites
// only the keys it changes.
type orderedObject struct {
	members []jsonMember
}

type jsonMember struct {
	Key   string
	Value json.RawMessage
}

func parseOrderedObject(raw []byte) (*orderedObject, error) {
	dec := json.NewDecoder(bytes.NewReader(raw))
	tok, err := dec.Token()
	if err != nil {
		return nil, err
	}
	if d, ok := tok.(json.Delim); !ok || d != '{' {
		return nil, errors.New("the top level is not a JSON object")
	}
	obj := &orderedObject{}
	for dec.More() {
		kt, err := dec.Token()
		if err != nil {
			return nil, err
		}
		key, ok := kt.(string)
		if !ok {
			return nil, errors.New("object key is not a string")
		}
		var v json.RawMessage
		if err := dec.Decode(&v); err != nil {
			return nil, err
		}
		obj.members = append(obj.members, jsonMember{Key: key, Value: v})
	}
	if _, err := dec.Token(); err != nil {
		return nil, err
	}
	if _, err := dec.Token(); err != io.EOF {
		return nil, errors.New("unexpected data after the top-level object")
	}
	return obj, nil
}

func (o *orderedObject) get(key string) (json.RawMessage, bool) {
	for _, m := range o.members {
		if strings.EqualFold(m.Key, key) {
			return m.Value, true
		}
	}
	return nil, false
}

// set replaces the first key that matches case-insensitively (dropping any other spellings of
// it) or appends a new one.
func (o *orderedObject) set(key string, value json.RawMessage) {
	kept := o.members[:0]
	placed := false
	for _, m := range o.members {
		if strings.EqualFold(m.Key, key) {
			if placed {
				continue
			}
			m = jsonMember{Key: key, Value: value}
			placed = true
		}
		kept = append(kept, m)
	}
	o.members = kept
	if !placed {
		o.members = append(o.members, jsonMember{Key: key, Value: value})
	}
}

func (o *orderedObject) marshalIndent() ([]byte, error) {
	var buf bytes.Buffer
	buf.WriteString("{")
	for i, m := range o.members {
		if i > 0 {
			buf.WriteString(",")
		}
		buf.WriteString("\n  ")
		k, err := json.Marshal(m.Key)
		if err != nil {
			return nil, err
		}
		buf.Write(k)
		buf.WriteString(": ")
		if err := json.Indent(&buf, m.Value, "  ", "  "); err != nil {
			return nil, err
		}
	}
	if len(o.members) > 0 {
		buf.WriteString("\n")
	}
	buf.WriteString("}\n")
	return buf.Bytes(), nil
}
