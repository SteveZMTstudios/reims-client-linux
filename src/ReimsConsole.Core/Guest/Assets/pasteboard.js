ObjC.import('Cocoa')
ObjC.import('Foundation')

function pb() {
    return $.NSPasteboard.generalPasteboard
}

function readChangeCount() {
    return String(pb().changeCount)
}

function readFiles() {
    const items = pb().pasteboardItems
    const urls = []
    if (items && !items.isNil()) {
        for (let i = 0; i < items.count; i++) {
            const val = items.objectAtIndex(i).stringForType($.NSPasteboardTypeFileURL)
            if (val && !val.isNil()) {
                const s = ObjC.unwrap(val)
                if (s) urls.push(s)
            }
        }
    }
    if (!urls.length && typeof pb().propertyListForType === 'function') {
        const paths = ObjC.deepUnwrap(pb().propertyListForType('NSFilenamesPboardType'))
        if (Array.isArray(paths)) {
            for (const p of paths) {
                if (typeof p === 'string' && p.startsWith('/')) {
                    urls.push(ObjC.unwrap($.NSURL.fileURLWithPath(p).absoluteString))
                }
            }
        }
    }
    return urls.join('\n')
}

function localFilePaths(urlListFile, ignoredRoots) {
    const raw = $.NSString.stringWithContentsOfFileEncodingError(
        urlListFile, $.NSUTF8StringEncoding, null
    )
    if (!raw || raw.isNil()) return ''
    const norm = v => v.normalize('NFC').toLowerCase().replace(/\/+$/, '')
    const ignored = ignoredRoots.filter(Boolean).flatMap(p => {
        const ns = $(p)
        return [
            p,
            ObjC.unwrap(ns.stringByStandardizingPath),
            ObjC.unwrap(ns.stringByResolvingSymlinksInPath),
        ]
    }).filter(p => typeof p === 'string' && p.startsWith('/')).map(norm)

    const out = new Set()
    for (const line of raw.js.split('\n').filter(Boolean)) {
        const u = $.NSURL.URLWithString(line)
        if (!u || u.isNil() || !u.isFileURL) continue
        const host = ObjC.unwrap(u.host)
        if (host && host !== 'localhost') continue
        const pathUrl = line.startsWith('file:///.file/') ? u.filePathURL : u
        if (!pathUrl || pathUrl.isNil()) continue
        const p = pathUrl.path
        if (!p || p.isNil()) continue
        const cands = [
            ObjC.unwrap(p),
            ObjC.unwrap(p.stringByStandardizingPath),
            ObjC.unwrap(p.stringByResolvingSymlinksInPath),
        ]
        if (cands.filter(n => typeof n === 'string').map(norm).some(n =>
            ignored.some(r => n === r || n.startsWith(r + '/') || r.startsWith(n + '/'))
        )) continue
        const chosen = (cands[1] || cands[0])?.replace(/\/+$/, '')
        if (chosen && chosen.startsWith('/') && !/[\x00-\x1f\x7f]/.test(chosen)) {
            out.add(chosen)
        }
    }
    return Array.from(out).join('\n')
}

function writeFiles(manifestFile, baseDir, expectedCount) {
    const txt = $.NSString.stringWithContentsOfFileEncodingError(
        manifestFile, $.NSUTF8StringEncoding, null
    )
    if (!txt || txt.isNil()) return 'err'
    const ev = JSON.parse(txt.js)
    if (!ev || typeof ev.drop_id !== 'string' || !Array.isArray(ev.items) || !ev.items.length) {
        return 'err'
    }
    const fm = $.NSFileManager.defaultManager
    const dir = baseDir + '/' + ev.drop_id
    const isDir = Ref()
    if (!fm.fileExistsAtPathIsDirectory(dir, isDir) || !isDir[0]) {
        return 'missing'
    }
    const items = []
    for (const name of ev.items) {
        if (!name || name === '.' || name === '..' || /[/\\\0]/.test(name)) return 'err'
        const p = dir + '/' + name
        if (!fm.fileExistsAtPath(p)) return 'missing'
        const url = $.NSURL.fileURLWithPath(p).absoluteString
        const pbItem = $.NSPasteboardItem.alloc.init
        if (!pbItem.setStringForType(url, $.NSPasteboardTypeFileURL)) return 'err'
        items.push(pbItem)
    }
    const board = pb()
    if (expectedCount && String(board.changeCount) !== String(expectedCount)) {
        return 'changed'
    }
    board.clearContents
    if (!board.writeObjects($(items))) return 'err'
    return 'ok'
}

function writePNG(filePath, expectedCount) {
    const data = $.NSData.dataWithContentsOfFile(filePath)
    if (!data || data.isNil()) return 'err'
    const board = pb()
    if (expectedCount && String(board.changeCount) !== String(expectedCount)) {
        return 'changed'
    }
    const item = $.NSPasteboardItem.alloc.init
    if (!item.setDataForType(data, $.NSPasteboardTypePNG)) return 'err'
    board.clearContents
    if (!board.writeObjects($([item]))) return 'err'
    return 'ok'
}

function writeText(filePath, expectedCount) {
    const str = $.NSString.stringWithContentsOfFileEncodingError(
        filePath, $.NSUTF8StringEncoding, null
    )
    if (!str || str.isNil()) return 'err'
    const board = pb()
    if (expectedCount && String(board.changeCount) !== String(expectedCount)) {
        return 'changed'
    }
    const item = $.NSPasteboardItem.alloc.init
    if (!item.setStringForType(str, $.NSPasteboardTypeString)) return 'err'
    board.clearContents
    if (!board.writeObjects($([item]))) return 'err'
    return 'ok'
}

function run(argv) {
    const [cmd, ...args] = argv
    if (cmd === 'change-count') return readChangeCount()
    if (cmd === 'read-files') return readFiles()
    if (cmd === 'local-file-paths') return localFilePaths(args[0], args.slice(1))
    if (cmd === 'write-files') return writeFiles(args[0], args[1], args[2])
    if (cmd === 'write-png') return writePNG(args[0], args[1])
    if (cmd === 'write-text') return writeText(args[0], args[1])
    if (cmd === 'manifest-id') {
        const txt = $.NSString.stringWithContentsOfFileEncodingError(
            args[0], $.NSUTF8StringEncoding, null
        )
        return JSON.parse(txt.js).drop_id
    }
    if (cmd === 'urlencode') {
        return encodeURIComponent(args[0] || '')
    }
    if (cmd === 'encode-ack') {
        return JSON.stringify({
            id: args[0] || '',
            ok: args[1] === 'true',
            output: args[2] || '',
        })
    }
    if (cmd === 'parse-commands') {
        const data = JSON.parse(args[0] || '{}')
        const cmds = Array.isArray(data.commands) ? data.commands : []
        return cmds.map(c => (c.id || '') + '\t' + (c.action || '')).join('\n')
    }
    throw Error('Unknown pasteboard command: ' + cmd)
}
