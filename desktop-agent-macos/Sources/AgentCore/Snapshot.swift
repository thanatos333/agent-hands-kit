import Foundation

/// Windows UiaOps.Snapshot after the tree walk: prune to interactive/content elements, assign IDs
/// that stay stable per element path, diff against the previous snapshot of the same window.
public final class SnapshotStore {
    private let lock = NSLock()
    private var cache: [String: AnyObject] = [:]
    private var cacheHwnd: Int64 = 0
    private var lastByWindow: [Int64: [String: (id: String, sig: String)]] = [:]

    public static let contentTypes: Set<String> = ["Text", "Edit", "Document", "Header", "HeaderItem", "DataItem", "ListItem",
                                                   "TreeItem", "MenuItem", "TabItem", "Hyperlink", "Image", "Custom"]
    public init() {}

    public var currentCacheHwnd: Int64 { lock.lock(); defer { lock.unlock() }; return cacheHwnd }

    public func element(_ id: String) throws -> AnyObject {
        lock.lock(); defer { lock.unlock() }
        if let h = cache[id] { return h }
        throw OpError("unknown element id '\(id)' — take a snapshot first (IDs are refreshed by each snapshot)")
    }

    public func build(tree: UITree, hwnd: Int64, maxElements: Int, region: [Int]?, diff: Bool) -> JObject {
        var truncated = tree.truncated
        // interesting = patterns, focusable+enabled, or named content
        func mark(_ n: UINode) {
            n.interesting = !n.patterns.isEmpty || (n.focusable && n.enabled) || (!n.name.isEmpty && SnapshotStore.contentTypes.contains(n.type))
            n.children.forEach(mark)
        }
        mark(tree.root)
        func intersects(_ n: UINode) -> Bool {
            guard let reg = region else { return true }
            guard let r = n.rect else { return false }
            return r[0] < reg[0] + reg[2] && reg[0] < r[0] + r[2] && r[1] < reg[1] + reg[3] && reg[1] < r[1] + r[3]
        }
        @discardableResult func keep(_ n: UINode, _ isRoot: Bool) -> Bool {
            var any = false
            for c in n.children { if keep(c, false) { any = true } }
            n.interesting = isRoot || any || (n.interesting && intersects(n))
            return n.interesting
        }
        keep(tree.root, true)

        lock.lock()
        let prevMap = lastByWindow[hwnd]
        lock.unlock()
        var fresh = 0
        if let pm = prevMap {
            for v in pm.values where v.id.hasPrefix("e") { if let num = Int(v.id.dropFirst()), num > fresh { fresh = num } }
        }
        var newCache: [String: AnyObject] = [:]
        var flat: [(rec: JObject, key: String, sig: String)] = []
        var kept = 0
        var limitHit = false

        func flatten(_ n: UINode, _ parentId: String, _ depth: Int, _ parentKey: String, _ sibling: inout [String: Int]) {
            if limitHit { return }
            if kept >= maxElements { limitHit = true; truncated = true; return }
            let discrim = depth == 0 ? "root" : (!n.aid.isEmpty ? n.aid : (!n.name.isEmpty ? n.name : n.type))
            let baseKey = n.type + ":" + discrim
            let occ = sibling[baseKey] ?? 0
            sibling[baseKey] = occ + 1
            let key = parentKey + "/" + baseKey + "@" + String(occ)
            let id: String
            if let old = prevMap?[key] { id = old.id } else { fresh += 1; id = "e\(fresh)" }
            kept += 1
            if let h = n.handle { newCache[id] = h }
            let rStr = n.rect.map { "\($0[0]),\($0[1]),\($0[2]),\($0[3])" } ?? "-"
            let sig = [n.type, n.name, rStr, n.enabled ? "1" : "0", n.value, n.toggle, n.selected ? "1" : "0"].joined(separator: "|")
            flat.append((describe(n, id, parentId, depth), key, sig))
            var childCounts: [String: Int] = [:]
            for c in n.children where c.interesting {
                flatten(c, id, depth + 1, key, &childCounts)
                if limitHit { return }
            }
        }
        var rootCounts: [String: Int] = [:]
        flatten(tree.root, "", 0, "", &rootCounts)

        var elements: [JSON] = []
        var changed: [JSON]? = nil
        var removed: [JSON]? = nil
        var isDiff = false
        lock.lock()
        cache = newCache
        cacheHwnd = hwnd
        var newMap: [String: (id: String, sig: String)] = [:]
        for f in flat { newMap[f.key] = (f.rec["id"]?.stringValue ?? "", f.sig) }
        if diff, let pm = prevMap {
            isDiff = true
            var ch: [JSON] = [], rm: [JSON] = []
            for f in flat {
                if let old = pm[f.key] {
                    if old.sig != f.sig { var r = f.rec; r["changed"] = .bool(true); ch.append(.object(r)) }
                } else { elements.append(.object(f.rec)) }
            }
            for (k, v) in pm.sorted(by: { $0.key < $1.key }) where newMap[k] == nil {
                rm.append(.obj([("wasId", .string(v.id)), ("key", .string(k))]))
            }
            changed = ch; removed = rm
        } else {
            elements = flat.map { .object($0.rec) }
        }
        lastByWindow[hwnd] = newMap
        lock.unlock()

        let wr = tree.root.rect ?? [0, 0, 0, 0]
        let window = JObject([
            ("hwnd", .int(hwnd)), ("name", .string(tree.root.name)), ("className", .string(tree.className)),
            ("processId", .int(tree.processId)),
            ("x", .int(wr[0])), ("y", .int(wr[1])), ("width", .int(wr[2])), ("height", .int(wr[3])),
            ("rawElements", .int(tree.rawCount)), ("keptElements", .int(flat.count)),
            ("truncated", .bool(truncated)), ("diff", .bool(isDiff)),
            ("legend", .string("id, p=parent, t=type, n=name, r=[x,y,w,h], en=0 if disabled, off=1 if offscreen, foc=1 if focused, pat=patterns, val=value, aid=automationId")),
            ("note", .string("Element IDs are stable across snapshots of the same window while the element's identity (type/automationId/name path) is unchanged, so IDs from an earlier snapshot remain clickable. Diff mode returns added in elements, changed in changed, removed (previous IDs) in removed; unchanged elements are not re-sent.")),
        ])
        var data = JObject([("window", .object(window)), ("elements", .array(elements))])
        if let c = changed { data["changed"] = .array(c) }
        if let r = removed { data["removed"] = .array(r) }
        return data
    }

    func describe(_ n: UINode, _ id: String, _ parentId: String, _ depth: Int) -> JObject {
        var d = JObject([("id", .string(id)), ("t", .string(n.type)), ("r", .ints(n.rect ?? []))])
        if !parentId.isEmpty { d["p"] = .string(parentId) }
        if depth > 0 { d["d"] = .int(depth) }
        if !n.name.isEmpty { d["n"] = .string(n.name) }
        if !n.aid.isEmpty { d["aid"] = .string(n.aid) }
        if !n.enabled { d["en"] = .int(0) }
        if n.offscreen { d["off"] = .int(1) }
        if n.focused { d["foc"] = .int(1) }
        if !n.patterns.isEmpty { d["pat"] = .array(n.patterns.map { .string($0) }) }
        if !n.value.isEmpty { d["val"] = .string(n.value) }
        if !n.toggle.isEmpty { d["tog"] = .string(n.toggle) }
        if n.selected { d["sel"] = .int(1) }
        return d
    }
}
