// apply-optional-tools-patch.mjs — patch 22 optional tools untuk local-mcp (antigravity-gemini-mcp).
// Jalankan: node apply-optional-tools-patch.mjs <repoPath> <comma-separated-tool-names>
// Idempotent & reversible: menghapus blok optional lama lalu menyisipkan tool yang dipilih.

import fs from 'node:fs';
import path from 'node:path';
import { spawnSync } from 'node:child_process';

const repoPath = process.argv[2];
const rawList = process.argv[3] ?? '';

if (!repoPath || !fs.existsSync(path.join(repoPath, 'src', 'tools.mjs'))) {
  console.log(JSON.stringify({
    ok: false,
    changed: false,
    enabledTools: [],
    toolsCount: 0,
    detail: 'Not an MCP repo: src/tools.mjs not found in ' + (repoPath || '(empty)'),
  }));
  process.exit(0);
}

const VALID_TOOLS = [
  'download_file',
  'zip_directory',
  'unzip_file',
  'sqlite_query',
  'http_request',
  'git_commit',
  'move_file',
  'copy_file',
  'file_info',
  'git_log',
  'git_branch',
  'read_image',
  'capture_window',
  'check_port',
  'kill_process_on_port',
  'search_files',
  'git_pull',
  'git_push',
  'get_active_windows',
  'ocr_image',
  'fetch_url',
  'manage_env_var',
];

const requested = [...new Set(
  rawList
    .split(',')
    .map((s) => s.trim())
    .filter((s) => VALID_TOOLS.includes(s))
)];

const HANDLER_MAP = {
  download_file: `async function toolDownloadFile(args) {
  const url = String(args.url ?? '').trim();
  if (!/^https?:\\/\\//i.test(url)) throw new Error('Only http:// and https:// URLs are allowed');
  const destPath = resolveSafePath(args.path);
  const maxBytes = 50 * 1024 * 1024;
  const controller = new AbortController();
  const timer = setTimeout(() => controller.abort(), 60_000);
  try {
    const res = await fetch(url, { signal: controller.signal, redirect: 'follow' });
    if (!res.ok) throw new Error('HTTP ' + res.status + ' ' + res.statusText);
    const contentLength = Number(res.headers.get('content-length'));
    if (Number.isFinite(contentLength) && contentLength > maxBytes) {
      controller.abort();
      throw new Error('File exceeds 50 MB limit (' + contentLength + ' bytes)');
    }
    const chunks = [];
    let totalBytes = 0;
    if (res.body && typeof res.body.getReader === 'function') {
      const reader = res.body.getReader();
      try {
        while (true) {
          const { done, value } = await reader.read();
          if (done) break;
          totalBytes += value.byteLength;
          if (totalBytes > maxBytes) {
            await reader.cancel().catch(() => {});
            controller.abort();
            throw new Error('File exceeds 50 MB limit (>' + maxBytes + ' bytes)');
          }
          chunks.push(Buffer.from(value.buffer, value.byteOffset, value.byteLength));
        }
      } finally {
        reader.releaseLock();
      }
    }
    const buf = Buffer.concat(chunks, totalBytes);
    fs.mkdirSync(path.dirname(destPath), { recursive: true });
    fs.writeFileSync(destPath, buf);
    return okJson({ downloaded: destPath, url, bytes: buf.length, contentType: res.headers.get('content-type') || '' });
  } finally {
    clearTimeout(timer);
  }
}`,

  zip_directory: `async function toolZipDirectory(args) {
  const srcDir = resolveSafePath(args.source_path);
  const destZip = resolveSafePath(args.destination_zip);
  if (!destZip.toLowerCase().endsWith('.zip')) throw new Error('destination_zip must end with .zip');
  const stat = fs.statSync(srcDir);
  if (!stat.isDirectory()) throw new Error('Not a directory: ' + srcDir);
  fs.mkdirSync(path.dirname(destZip), { recursive: true });
  if (process.platform === 'win32') {
    const r = await __mcpRunProcessAsync('powershell', [
      '-NoProfile', '-NonInteractive', '-Command',
      'Compress-Archive -LiteralPath $env:MCP_ZIP_SRC -DestinationPath $env:MCP_ZIP_DST -Force',
    ], {
      timeout: 120_000,
      env: { ...process.env, MCP_ZIP_SRC: srcDir, MCP_ZIP_DST: destZip },
    });
    if (r.status !== 0) throw new Error('Compress-Archive failed: ' + (r.stderr || r.stdout || 'unknown error').trim());
  } else {
    const r = await __mcpRunProcessAsync('zip', ['-r', destZip, '.'], { cwd: srcDir, timeout: 120_000 });
    if (r.status !== 0) throw new Error('zip failed: ' + (r.stderr || r.stdout || 'unknown error').trim());
  }
  const size = fs.statSync(destZip).size;
  return okJson({ archived: srcDir, zip: destZip, bytes: size });
}`,

  unzip_file: `async function toolUnzipFile(args) {
  const zipPath = resolveSafePath(args.zip_path);
  const destDir = resolveSafePath(args.destination_dir);
  const stat = fs.statSync(zipPath);
  if (!stat.isFile()) throw new Error('Not a file: ' + zipPath);
  fs.mkdirSync(destDir, { recursive: true });
  if (process.platform === 'win32') {
    const psScript = [
      '$ErrorActionPreference = "Stop"',
      'Add-Type -AssemblyName System.IO.Compression.FileSystem',
      '$zipPath = $env:MCP_ZIP_SRC',
      '$destDir = [System.IO.Path]::GetFullPath($env:MCP_ZIP_DST)',
      '$sep = [System.IO.Path]::DirectorySeparatorChar',
      '$altSep = [System.IO.Path]::AltDirectorySeparatorChar',
      '$destTrimmed = $destDir.TrimEnd($sep, $altSep)',
      '$destPrefix = $destTrimmed + $sep',
      '$maxEntries = 10000',
      '$maxTotalBytes = [int64](500 * 1024 * 1024)',
      '$zip = [System.IO.Compression.ZipFile]::OpenRead($zipPath)',
      'try {',
      '  if ($zip.Entries.Count -gt $maxEntries) {',
      '    throw ("Zip archive exceeds maximum allowed entry count (" + $maxEntries + ").")',
      '  }',
      '  [int64]$totalBytes = 0',
      '  foreach ($entry in $zip.Entries) {',
      '    $rel = $entry.FullName -replace "/", $sep',
      '    if ([System.IO.Path]::IsPathRooted($rel)) {',
      '      throw ("Unsafe zip entry path (rooted): " + $entry.FullName)',
      '    }',
      '    $targetPath = [System.IO.Path]::GetFullPath([System.IO.Path]::Combine($destDir, $rel))',
      '    if (-not ($targetPath.StartsWith($destPrefix, [System.StringComparison]::OrdinalIgnoreCase) -or $targetPath.Equals($destTrimmed, [System.StringComparison]::OrdinalIgnoreCase))) {',
      '      throw ("Unsafe zip entry path (Zip Slip blocked): " + $entry.FullName)',
      '    }',
      '    $totalBytes += $entry.Length',
      '    if ($totalBytes -gt $maxTotalBytes) {',
      '      throw "Zip archive exceeds maximum uncompressed size (500 MB)."',
      '    }',
      '  }',
      '  [int64]$writtenBytes = 0',
      '  $buf = New-Object byte[] 81920',
      '  foreach ($entry in $zip.Entries) {',
      '    $rel = $entry.FullName -replace "/", $sep',
      '    $targetPath = [System.IO.Path]::GetFullPath([System.IO.Path]::Combine($destDir, $rel))',
      '    if ($entry.FullName.EndsWith("/") -or $entry.FullName.EndsWith([string][char]92)) {',
      '      [System.IO.Directory]::CreateDirectory($targetPath) | Out-Null',
      '      continue',
      '    }',
      '    $parentDir = [System.IO.Path]::GetDirectoryName($targetPath)',
      '    if ($parentDir) { [System.IO.Directory]::CreateDirectory($parentDir) | Out-Null }',
      '    $inStream = $entry.Open()',
      '    try {',
      '      $outStream = [System.IO.File]::Create($targetPath)',
      '      try {',
      '        while (($n = $inStream.Read($buf, 0, $buf.Length)) -gt 0) {',
      '          $writtenBytes += $n',
      '          if ($writtenBytes -gt $maxTotalBytes) {',
      '            throw "Zip archive exceeded maximum uncompressed size during extraction (500 MB)."',
      '          }',
      '          $outStream.Write($buf, 0, $n)',
      '        }',
      '      } finally { $outStream.Dispose() }',
      '    } finally { $inStream.Dispose() }',
      '  }',
      '} finally {',
      '  $zip.Dispose()',
      '}',
    ].join('\\n');
    const r = await __mcpRunProcessAsync('powershell', ['-NoProfile', '-NonInteractive', '-Command', psScript], {
      timeout: 120_000,
      env: { ...process.env, MCP_ZIP_SRC: zipPath, MCP_ZIP_DST: destDir },
    });
    if (r.status !== 0) throw new Error('unzip_file failed: ' + (r.stderr || r.stdout || 'unknown error').trim());
  } else {
    const listRes = await __mcpRunProcessAsync('unzip', ['-Z1', zipPath], { timeout: 30_000 });
    if (listRes.status !== 0) throw new Error('unzip list failed: ' + (listRes.stderr || listRes.stdout || 'unknown error').trim());
    const entries = (listRes.stdout || '').split(/\\r?\\n/).filter(Boolean);
    if (entries.length > 10000) throw new Error('Zip archive exceeds maximum allowed entry count (10000).');
    const resolvedDest = path.resolve(destDir);
    const destPrefix = resolvedDest.endsWith(path.sep) ? resolvedDest : resolvedDest + path.sep;
    for (const entry of entries) {
      if (path.isAbsolute(entry) || entry.startsWith('\\\\')) {
        throw new Error('Unsafe zip entry path (rooted): ' + entry);
      }
      const target = path.resolve(resolvedDest, entry);
      if (target !== resolvedDest && !target.startsWith(destPrefix)) {
        throw new Error('Unsafe zip entry path (Zip Slip blocked): ' + entry);
      }
    }
    const r = await __mcpRunProcessAsync('unzip', ['-o', zipPath, '-d', destDir], { timeout: 120_000 });
    if (r.status !== 0) throw new Error('unzip failed: ' + (r.stderr || r.stdout || 'unknown error').trim());
  }
  return okJson({ extracted: zipPath, destination: destDir });
}`,

  sqlite_query: `async function toolSqliteQuery(args) {
  const dbPath = resolveSafePath(args.db_path);
  const sql = String(args.query ?? '').trim();
  const parsedMax = Number(args.max_rows ?? 200);
  const maxRows = Math.min(Math.max(Number.isFinite(parsedMax) ? Math.trunc(parsedMax) : 200, 1), 1000);
  if (!sql) throw new Error('query is required');
  if (!/^(SELECT|PRAGMA|EXPLAIN|WITH)\\b/i.test(sql)) {
    throw new Error('Only read-only queries (SELECT, PRAGMA, EXPLAIN, WITH) are allowed');
  }
  if (/\\b(INSERT|UPDATE|DELETE|DROP|ALTER|CREATE|ATTACH|DETACH|VACUUM|REPLACE|REINDEX)\\b/i.test(sql)) {
    throw new Error('Write/DDL statements are not permitted in sqlite_query');
  }
  let DatabaseSync;
  try {
    ({ DatabaseSync } = await import('node:sqlite'));
  } catch {
    throw new Error('Built-in node:sqlite requires Node.js 22.5+');
  }
  const db = new DatabaseSync(dbPath, { readOnly: true });
  try {
    const stmt = db.prepare(sql);
    const rows = [];
    let truncated = false;
    if (typeof stmt.iterate === 'function') {
      for (const row of stmt.iterate()) {
        if (rows.length >= maxRows) {
          truncated = true;
          break;
        }
        rows.push(row);
      }
    } else {
      const allRows = stmt.all();
      truncated = allRows.length > maxRows;
      rows.push(...(truncated ? allRows.slice(0, maxRows) : allRows));
    }
    return okJson({ db: dbPath, rowCount: rows.length, truncated, rows });
  } finally {
    db.close();
  }
}`,

  http_request: `async function toolHttpRequest(args) {
  const url = String(args.url ?? '').trim();
  if (!/^https?:\\/\\//i.test(url)) throw new Error('Only http:// and https:// URLs are allowed');
  const method = String(args.method ?? 'GET').toUpperCase();
  const parsedTimeout = Number(args.timeout_ms ?? 15000);
  const timeoutMs = Math.min(Math.max(Number.isFinite(parsedTimeout) ? Math.trunc(parsedTimeout) : 15000, 1000), 60000);
  const maxBodyChars = 65536;
  const maxReadBytes = maxBodyChars * 4;
  const controller = new AbortController();
  const timer = setTimeout(() => controller.abort(), timeoutMs);
  try {
    const init = { method, signal: controller.signal, redirect: 'follow' };
    if (args.headers && typeof args.headers === 'object') init.headers = args.headers;
    if (args.body !== undefined && method !== 'GET' && method !== 'HEAD') {
      init.body = typeof args.body === 'string' ? args.body : JSON.stringify(args.body);
    }
    const res = await fetch(url, init);
    const chunks = [];
    let keptBytes = 0;
    let byteTruncated = false;
    if (res.body && typeof res.body.getReader === 'function') {
      const reader = res.body.getReader();
      try {
        while (true) {
          const { done, value } = await reader.read();
          if (done) break;
          if (keptBytes + value.byteLength > maxReadBytes) {
            const remain = maxReadBytes - keptBytes;
            if (remain > 0) {
              chunks.push(Buffer.from(value.buffer, value.byteOffset, remain));
              keptBytes += remain;
            }
            byteTruncated = true;
            await reader.cancel().catch(() => {});
            break;
          }
          chunks.push(Buffer.from(value.buffer, value.byteOffset, value.byteLength));
          keptBytes += value.byteLength;
        }
      } finally {
        reader.releaseLock();
      }
    }
    const rawBody = new TextDecoder('utf-8', { fatal: false }).decode(Buffer.concat(chunks, keptBytes));
    const truncated = byteTruncated || rawBody.length > maxBodyChars;
    const headersObj = {};
    res.headers.forEach((v, k) => { headersObj[k] = v; });
    return okJson({
      url: res.url,
      status: res.status,
      statusText: res.statusText,
      headers: headersObj,
      truncated,
      body: rawBody.length > maxBodyChars ? rawBody.slice(0, maxBodyChars) : rawBody,
    });
  } finally {
    clearTimeout(timer);
  }
}`,

  git_commit: `async function toolGitCommit(args) {
  const projectPath = resolveSafePath(args.project_path);
  const message = String(args.message ?? '').trim();
  if (!message) throw new Error('Commit message is required');
  const files = Array.isArray(args.files) ? args.files.map((f) => String(f)).filter(Boolean) : [];
  if (files.length > 0) {
    const addRes = await __mcpRunProcessAsync('git', ['add', '--', ...files], { cwd: projectPath, timeout: 60_000 });
    if (addRes.status !== 0) throw new Error('git add failed: ' + (addRes.stderr || addRes.stdout || '').trim());
  } else if (args.stage_all !== false) {
    const addRes = await __mcpRunProcessAsync('git', ['add', '-A'], { cwd: projectPath, timeout: 60_000 });
    if (addRes.status !== 0) throw new Error('git add -A failed: ' + (addRes.stderr || addRes.stdout || '').trim());
  }
  const commitRes = await __mcpRunProcessAsync('git', ['commit', '-m', message], { cwd: projectPath, timeout: 60_000 });
  if (commitRes.status !== 0) {
    throw new Error('git commit failed: ' + (commitRes.stderr || commitRes.stdout || '').trim());
  }
  return okJson({ projectPath, message, output: (commitRes.stdout || '').trim() });
}`,

  move_file: `async function toolMoveFile(args) {
  const srcPath = resolveSafePath(args.source_path);
  const destPath = resolveSafePath(args.destination_path);
  const overwrite = Boolean(args.overwrite);
  const normPath = (p) => {
    const resolved = path.resolve(p);
    return process.platform === 'win32' ? resolved.toLowerCase() : resolved;
  };
  const isAllowedRoot = (p) => config.allowedRoots.some((r) => normPath(r) === normPath(p));
  const isSameOrInside = (parent, child) => {
    const np = normPath(parent).replace(/[\\\\/]+$/, '');
    const nc = normPath(child).replace(/[\\\\/]+$/, '');
    return nc === np || nc.startsWith(np + path.sep);
  };
  if (isAllowedRoot(srcPath)) {
    throw new Error('Refusing to move an allowed root itself: ' + srcPath);
  }
  if (!fs.existsSync(srcPath)) throw new Error('Source path not found: ' + srcPath);
  if (isSameOrInside(srcPath, destPath)) {
    throw new Error('Refusing to move a path into itself: ' + destPath);
  }
  if (fs.existsSync(destPath)) {
    if (!overwrite) throw new Error('Destination already exists (set overwrite=true to replace): ' + destPath);
    if (isAllowedRoot(destPath)) {
      throw new Error('Refusing to overwrite an allowed root itself: ' + destPath);
    }
    fs.rmSync(destPath, { recursive: true, force: true });
  }
  fs.mkdirSync(path.dirname(destPath), { recursive: true });
  try {
    fs.renameSync(srcPath, destPath);
  } catch (err) {
    if (err && err.code === 'EXDEV') {
      fs.cpSync(srcPath, destPath, { recursive: true, force: true });
      fs.rmSync(srcPath, { recursive: true, force: true });
    } else {
      throw err;
    }
  }
  return okJson({ moved: srcPath, destination: destPath });
}`,

  copy_file: `async function toolCopyFile(args) {
  const srcPath = resolveSafePath(args.source_path);
  const destPath = resolveSafePath(args.destination_path);
  const overwrite = Boolean(args.overwrite);
  const normPath = (p) => {
    const resolved = path.resolve(p);
    return process.platform === 'win32' ? resolved.toLowerCase() : resolved;
  };
  const isAllowedRoot = (p) => config.allowedRoots.some((r) => normPath(r) === normPath(p));
  const isSameOrInside = (parent, child) => {
    const np = normPath(parent).replace(/[\\\\/]+$/, '');
    const nc = normPath(child).replace(/[\\\\/]+$/, '');
    return nc === np || nc.startsWith(np + path.sep);
  };
  const stat = fs.statSync(srcPath);
  if (stat.isDirectory() && isSameOrInside(srcPath, destPath)) {
    throw new Error('Refusing to copy a directory into itself: ' + destPath);
  }
  if (fs.existsSync(destPath)) {
    if (!overwrite) {
      throw new Error('Destination already exists (set overwrite=true to replace): ' + destPath);
    }
    if (isAllowedRoot(destPath)) {
      throw new Error('Refusing to overwrite an allowed root itself: ' + destPath);
    }
  }
  fs.mkdirSync(path.dirname(destPath), { recursive: true });
  fs.cpSync(srcPath, destPath, { recursive: true, force: overwrite, errorOnExist: !overwrite });
  return okJson({ copied: srcPath, destination: destPath, isDirectory: stat.isDirectory() });
}`,

  file_info: `async function toolFileInfo(args) {
  const targetPath = resolveSafePath(args.path);
  if (!fs.existsSync(targetPath)) {
    return okJson({ path: targetPath, exists: false });
  }
  const stat = fs.statSync(targetPath);
  const info = {
    path: targetPath,
    exists: true,
    isFile: stat.isFile(),
    isDirectory: stat.isDirectory(),
    sizeBytes: stat.size,
    createdAt: stat.birthtime.toISOString(),
    modifiedAt: stat.mtime.toISOString(),
  };
  if (stat.isFile()) {
    const { createHash } = await import('node:crypto');
    const hash = createHash('sha256');
    const fd = fs.openSync(targetPath, 'r');
    let isBinary = false;
    let firstChunk = true;
    let lineCount = stat.size === 0 ? 0 : 1;
    const countLines = stat.size <= 20 * 1024 * 1024;
    const buf = Buffer.allocUnsafe(65536);
    try {
      let bytesRead = 0;
      while ((bytesRead = fs.readSync(fd, buf, 0, buf.length, null)) > 0) {
        const slice = buf.subarray(0, bytesRead);
        hash.update(slice);
        if (firstChunk) {
          const probeLen = Math.min(bytesRead, 8192);
          for (let i = 0; i < probeLen; i++) {
            if (slice[i] === 0) {
              isBinary = true;
              break;
            }
          }
          firstChunk = false;
        }
        if (countLines && !isBinary) {
          for (let i = 0; i < bytesRead; i++) {
            if (slice[i] === 10) lineCount++;
          }
        }
      }
    } finally {
      fs.closeSync(fd);
    }
    info.sha256 = hash.digest('hex');
    info.isBinary = isBinary;
    if (countLines && !isBinary) info.lineCount = lineCount;
  }
  return okJson(info);
}`,

  git_log: `async function toolGitLog(args) {
  const projectPath = resolveSafePath(args.project_path);
  const parsedLimit = Number(args.limit ?? 20);
  const limit = Math.min(Math.max(Number.isFinite(parsedLimit) ? Math.trunc(parsedLimit) : 20, 1), 100);
  const gitArgs = ['log', '-n', String(limit), '--pretty=format:%H%x1f%h%x1f%an%x1f%ae%x1f%aI%x1f%s%x1e'];
  if (args.include_stats) gitArgs.push('--shortstat');
  if (args.branch && String(args.branch).trim()) {
    const ref = String(args.branch).trim();
    if (ref.startsWith('-')) throw new Error('Invalid branch/ref name');
    gitArgs.push(ref);
  }
  if (args.file_path && String(args.file_path).trim()) {
    gitArgs.push('--', String(args.file_path).trim());
  }
  const r = await __mcpRunProcessAsync('git', gitArgs, { cwd: projectPath, timeout: 30_000 });
  if (r.status !== 0) throw new Error('git log failed: ' + (r.stderr || r.stdout || '').trim());
  const commits = [];
  const rawRecords = (r.stdout || '').split('\\x1e');
  for (const rec of rawRecords) {
    const trimmed = rec.trim();
    if (!trimmed) continue;
    const parts = trimmed.split('\\x1f');
    if (parts.length < 6) continue;
    const subjectAndStat = parts[5].split(/\\r?\\n/).map((s) => s.trim()).filter(Boolean);
    const entry = {
      hash: parts[0],
      shortHash: parts[1],
      author: parts[2],
      email: parts[3],
      date: parts[4],
      subject: subjectAndStat[0] || '',
    };
    if (args.include_stats && subjectAndStat.length > 1) {
      entry.stats = subjectAndStat.slice(1).join(' ');
    }
    commits.push(entry);
  }
  return okJson({ projectPath, count: commits.length, commits });
}`,

  git_branch: `async function toolGitBranch(args) {
  const projectPath = resolveSafePath(args.project_path);
  const action = String(args.action ?? 'list').trim().toLowerCase();
  const runGit = async (gitArgs) => {
    const r = await __mcpRunProcessAsync('git', gitArgs, { cwd: projectPath, timeout: 30_000 });
    if (r.status !== 0) throw new Error('git ' + gitArgs[0] + ' failed: ' + (r.stderr || r.stdout || '').trim());
    return (r.stdout || '').trim();
  };
  if (action === 'list') {
    const out = await runGit(['branch', '--format=%(HEAD)|%(refname:short)|%(objectname:short)|%(subject)']);
    const branches = out
      .split(/\\r?\\n/)
      .filter(Boolean)
      .map((line) => {
        const [head, name, hash, ...rest] = line.split('|');
        return { current: head === '*', name, shortHash: hash || '', subject: rest.join('|') };
      });
    return okJson({ projectPath, branches });
  }
  const name = String(args.name ?? '').trim();
  if (!name || name.startsWith('-')) throw new Error('Valid branch name is required');
  if (action === 'create') {
    const gitArgs = ['checkout', '-b', name];
    if (args.start_point && String(args.start_point).trim()) {
      const sp = String(args.start_point).trim();
      if (sp.startsWith('-')) throw new Error('Invalid start_point');
      gitArgs.push(sp);
    }
    const output = await runGit(gitArgs);
    return okJson({ projectPath, action, branch: name, output });
  }
  if (action === 'checkout') {
    const output = await runGit(['checkout', name]);
    return okJson({ projectPath, action, branch: name, output });
  }
  if (action === 'delete') {
    const output = await runGit(['branch', '-d', name]);
    return okJson({ projectPath, action, branch: name, output });
  }
  throw new Error('Unsupported action: ' + action + ' (use list, create, checkout, or delete)');
}`,

  read_image: `async function toolReadImage(args) {
  const filePath = resolveSafePath(args.path);
  const stat = fs.statSync(filePath);
  if (!stat.isFile()) throw new Error('Not a file: ' + filePath);
  const maxBytes = 10 * 1024 * 1024;
  if (stat.size > maxBytes) throw new Error('Image exceeds 10 MB limit (' + stat.size + ' bytes)');
  const ext = path.extname(filePath).toLowerCase();
  const mimeMap = {
    '.png': 'image/png',
    '.jpg': 'image/jpeg',
    '.jpeg': 'image/jpeg',
    '.webp': 'image/webp',
    '.gif': 'image/gif',
    '.bmp': 'image/bmp',
    '.ico': 'image/x-icon',
    '.svg': 'image/svg+xml',
  };
  const mimeType = mimeMap[ext];
  if (!mimeType) throw new Error('Unsupported image extension: ' + (ext || '(none)'));
  const buf = fs.readFileSync(filePath);
  return {
    content: [
      { type: 'image', data: buf.toString('base64'), mimeType },
      { type: 'text', text: JSON.stringify({ path: filePath, mimeType, bytes: buf.length }) },
    ],
  };
}`,

  capture_window: `async function toolCaptureWindow(args) {
  if (process.platform !== 'win32') {
    throw new Error('capture_window is only supported on Windows');
  }
  const outPath = resolveSafePath(args.output_path);
  if (!outPath.toLowerCase().endsWith('.png')) {
    throw new Error('output_path must end with .png');
  }
  fs.mkdirSync(path.dirname(outPath), { recursive: true });
  const procFilter = String(args.process_name ?? '').trim();
  const titleFilter = String(args.window_title ?? '').trim();
  const psScript = [
    '$ErrorActionPreference = "Stop"',
    'Add-Type -AssemblyName System.Drawing',
    'Add-Type -AssemblyName System.Windows.Forms',
    'Add-Type @"',
    'using System;',
    'using System.Runtime.InteropServices;',
    'public static class McpWinCap {',
    '  [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left; public int Top; public int Right; public int Bottom; }',
    '  [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);',
    '  [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr hWnd, IntPtr hdcBlt, uint nFlags);',
    '  [DllImport("dwmapi.dll")] public static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out RECT pvAttribute, int cbAttribute);',
    '}',
    '"@',
    '$outPath = $env:MCP_CAP_OUT',
    '$procFilter = $env:MCP_CAP_PROC',
    '$titleFilter = $env:MCP_CAP_TITLE',
    '$target = $null',
    'if ($procFilter -or $titleFilter) {',
    '  $procs = Get-Process | Where-Object { $_.MainWindowHandle -ne [IntPtr]::Zero }',
    '  if ($procFilter) { $procs = $procs | Where-Object { $_.ProcessName -like ("*" + $procFilter + "*") } }',
    '  if ($titleFilter) { $procs = $procs | Where-Object { $_.MainWindowTitle -like ("*" + $titleFilter + "*") } }',
    '  $target = $procs | Select-Object -First 1',
    '  if (-not $target) {',
    '    $avail = (Get-Process | Where-Object { $_.MainWindowHandle -ne [IntPtr]::Zero -and $_.MainWindowTitle } | Select-Object -First 15 | ForEach-Object { $_.ProcessName + ": " + $_.MainWindowTitle }) -join "; "',
    '    throw ("Matching visible window not found. Open windows: " + $avail)',
    '  }',
    '  $rect = New-Object McpWinCap+RECT',
    '  $hr = [McpWinCap]::DwmGetWindowAttribute($target.MainWindowHandle, 9, [ref]$rect, [System.Runtime.InteropServices.Marshal]::SizeOf($rect))',
    '  if ($hr -ne 0) { [void][McpWinCap]::GetWindowRect($target.MainWindowHandle, [ref]$rect) }',
    '  $w = $rect.Right - $rect.Left; $h = $rect.Bottom - $rect.Top',
    '  if ($w -le 0 -or $h -le 0) { throw "Target window is minimized or has zero size." }',
    '  $bmp = New-Object System.Drawing.Bitmap($w, $h)',
    '  $g = [System.Drawing.Graphics]::FromImage($bmp)',
    '  try {',
    '    $hdc = $g.GetHdc()',
    '    $ok = [McpWinCap]::PrintWindow($target.MainWindowHandle, $hdc, 2)',
    '    $g.ReleaseHdc($hdc)',
    '    if (-not $ok) { $g.CopyFromScreen($rect.Left, $rect.Top, 0, 0, $bmp.Size) }',
    '    $bmp.Save($outPath, [System.Drawing.Imaging.ImageFormat]::Png)',
    '  } finally { $g.Dispose(); $bmp.Dispose() }',
    '  @{ width = $w; height = $h; processName = $target.ProcessName; windowTitle = $target.MainWindowTitle } | ConvertTo-Json -Compress',
    '} else {',
    '  $b = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds',
    '  $bmp = New-Object System.Drawing.Bitmap($b.Width, $b.Height)',
    '  $g = [System.Drawing.Graphics]::FromImage($bmp)',
    '  try {',
    '    $g.CopyFromScreen($b.Location, [System.Drawing.Point]::Empty, $b.Size)',
    '    $bmp.Save($outPath, [System.Drawing.Imaging.ImageFormat]::Png)',
    '  } finally { $g.Dispose(); $bmp.Dispose() }',
    '  @{ width = $b.Width; height = $b.Height; processName = "PrimaryScreen"; windowTitle = "PrimaryScreen" } | ConvertTo-Json -Compress',
    '}',
  ].join('\\n');
  const r = await __mcpRunProcessAsync('powershell', ['-NoProfile', '-NonInteractive', '-Command', psScript], {
    timeout: 30_000,
    env: { ...process.env, MCP_CAP_OUT: outPath, MCP_CAP_PROC: procFilter, MCP_CAP_TITLE: titleFilter },
  });
  if (r.status !== 0) {
    throw new Error('capture_window failed: ' + (r.stderr || r.stdout || 'unknown error').trim());
  }
  const lines = (r.stdout || '').trim().split(/\\r?\\n/).filter(Boolean);
  let meta = {};
  try { meta = JSON.parse(lines[lines.length - 1] || '{}'); } catch { meta = {}; }
  const bytes = fs.existsSync(outPath) ? fs.statSync(outPath).size : 0;
  return okJson({ captured: outPath, bytes, ...meta });
}`,

  check_port: `async function toolCheckPort(args) {
  const port = Number(args.port);
  if (!Number.isInteger(port) || port < 1 || port > 65535) {
    throw new Error('port must be an integer between 1 and 65535');
  }
  const host = String(args.host ?? '127.0.0.1').trim() || '127.0.0.1';
  const net = await import('node:net');
  const reachable = await new Promise((resolve) => {
    const sock = net.createConnection({ host, port });
    const done = (val) => {
      try { sock.destroy(); } catch {}
      resolve(val);
    };
    sock.setTimeout(1500);
    sock.once('connect', () => done(true));
    sock.once('timeout', () => done(false));
    sock.once('error', () => done(false));
  });
  const processes = [];
  if (process.platform === 'win32') {
    const ps = [
      '$p = [int]$env:MCP_CHK_PORT',
      '$conns = Get-NetTCPConnection -LocalPort $p -State Listen -ErrorAction SilentlyContinue',
      '$pids = @($conns | Select-Object -ExpandProperty OwningProcess -Unique)',
      '$out = foreach ($id in $pids) {',
      '  $proc = Get-Process -Id $id -ErrorAction SilentlyContinue',
      '  [pscustomobject]@{ pid = $id; name = if ($proc) { $proc.ProcessName } else { "unknown" } }',
      '}',
      '@($out) | ConvertTo-Json -Compress',
    ].join('; ');
    const r = await __mcpRunProcessAsync('powershell', ['-NoProfile', '-NonInteractive', '-Command', ps], {
      timeout: 10_000,
      env: { ...process.env, MCP_CHK_PORT: String(port) },
    });
    if (r.status === 0 && r.stdout && r.stdout.trim()) {
      try {
        const parsed = JSON.parse(r.stdout.trim());
        const arr = Array.isArray(parsed) ? parsed : [parsed];
        for (const item of arr) {
          if (item && item.pid) processes.push({ pid: Number(item.pid), name: String(item.name || 'unknown') });
        }
      } catch {
        // Abaikan jika JSON kosong
      }
    }
  } else {
    const r = await __mcpRunProcessAsync('lsof', ['-iTCP:' + port, '-sTCP:LISTEN', '-n', '-P', '-F', 'pc'], {
      timeout: 10_000,
    });
    if (r.status === 0 && r.stdout) {
      let curPid = null;
      for (const line of r.stdout.split(/\\r?\\n/)) {
        if (line.startsWith('p')) curPid = Number(line.slice(1));
        else if (line.startsWith('c') && curPid) {
          processes.push({ pid: curPid, name: line.slice(1) });
          curPid = null;
        }
      }
    }
  }
  return okJson({ host, port, inUse: reachable || processes.length > 0, reachable, processes });
}`,

  kill_process_on_port: `async function toolKillProcessOnPort(args) {
  const port = Number(args.port);
  if (!Number.isInteger(port) || port < 1024 || port > 65535) {
    throw new Error('port must be an integer between 1024 and 65535 (system/privileged ports are blocked)');
  }
  const force = Boolean(args.force);
  const dryRun = Boolean(args.dry_run);
  const protectedNames = new Set(['system', 'idle', 'registry', 'smss', 'csrss', 'wininit', 'services', 'lsass', 'svchost', 'explorer', 'dwm']);
  const selfPid = process.pid;

  if (process.platform !== 'win32') {
    throw new Error('kill_process_on_port is only supported on Windows');
  }

  const psScript = [
    '$ErrorActionPreference = "Stop"',
    '$p = [int]$env:MCP_KILL_PORT',
    '$forceKill = ($env:MCP_KILL_FORCE -eq "1")',
    '$isDryRun = ($env:MCP_KILL_DRY -eq "1")',
    '$self = [int]$env:MCP_KILL_SELF_PID',
    '$protected = @("system","idle","registry","smss","csrss","wininit","services","lsass","svchost","explorer","dwm")',
    '$conns = Get-NetTCPConnection -LocalPort $p -State Listen -ErrorAction SilentlyContinue',
    '$pids = @($conns | Select-Object -ExpandProperty OwningProcess -Unique | Where-Object { $_ -and $_ -gt 4 })',
    '$results = foreach ($procId in $pids) {',
    '  $proc = Get-Process -Id $procId -ErrorAction SilentlyContinue',
    '  $name = if ($proc) { $proc.ProcessName } else { "unknown" }',
    '  if ($procId -eq $self) {',
    '    [pscustomobject]@{ pid = $procId; name = $name; action = "skipped"; reason = "Refusing to stop the MCP server process itself" }',
    '    continue',
    '  }',
    '  if ($protected -contains $name.ToLowerInvariant()) {',
    '    [pscustomobject]@{ pid = $procId; name = $name; action = "skipped"; reason = "Refusing to stop protected Windows system process" }',
    '    continue',
    '  }',
    '  if ($isDryRun) {',
    '    [pscustomobject]@{ pid = $procId; name = $name; action = "would_stop"; reason = "dry_run=true" }',
    '    continue',
    '  }',
    '  try {',
    '    if ($forceKill) { Stop-Process -Id $procId -Force -ErrorAction Stop } else { Stop-Process -Id $procId -ErrorAction Stop }',
    '    [pscustomobject]@{ pid = $procId; name = $name; action = "stopped"; reason = $null }',
    '  } catch {',
    '    [pscustomobject]@{ pid = $procId; name = $name; action = "failed"; reason = $_.Exception.Message }',
    '  }',
    '}',
    '@($results) | ConvertTo-Json -Compress',
  ].join('\\n');

  const r = await __mcpRunProcessAsync('powershell', ['-NoProfile', '-NonInteractive', '-Command', psScript], {
    timeout: 15_000,
    env: {
      ...process.env,
      MCP_KILL_PORT: String(port),
      MCP_KILL_FORCE: force ? '1' : '0',
      MCP_KILL_DRY: dryRun ? '1' : '0',
      MCP_KILL_SELF_PID: String(selfPid),
    },
  });
  if (r.status !== 0) {
    throw new Error('kill_process_on_port failed: ' + (r.stderr || r.stdout || 'unknown error').trim());
  }
  const raw = (r.stdout || '').trim();
  let targets = [];
  if (raw) {
    const parsed = JSON.parse(raw);
    targets = Array.isArray(parsed) ? parsed : [parsed];
  }
  targets = targets.filter((t) => Boolean(t && t.pid && Number(t.pid) > 4));
  const stoppedCount = targets.filter((t) => t.action === 'stopped' && !protectedNames.has(String(t.name || '').toLowerCase())).length;
  return okJson({
    port,
    dryRun,
    force,
    matchedCount: targets.length,
    stoppedCount,
    processes: targets,
  });
}`,

  search_files: `async function toolSearchFiles(args) {
  const rootDir = resolveSafePath(args.path);
  const pattern = String(args.pattern ?? '').trim();
  if (!pattern) throw new Error('pattern is required (e.g. "*.cs" or "*ViewModel*")');
  if (pattern.length > 256) throw new Error('pattern exceeds maximum length (256)');
  const stat = fs.statSync(rootDir);
  if (!stat.isDirectory()) throw new Error('Not a directory: ' + rootDir);
  const kind = String(args.type ?? 'all').toLowerCase();
  const caseSensitive = Boolean(args.case_sensitive);
  const includeHidden = Boolean(args.include_hidden);
  const parsedDepth = Number(args.max_depth ?? 8);
  const maxDepth = Math.min(Math.max(Number.isFinite(parsedDepth) ? Math.trunc(parsedDepth) : 8, 1), 20);
  const parsedResults = Number(args.max_results ?? 200);
  const maxResults = Math.min(Math.max(Number.isFinite(parsedResults) ? Math.trunc(parsedResults) : 200, 1), 1000);
  const skipDirs = new Set(['.git', 'node_modules', 'bin', 'obj', '.vs', 'dist']);

  const normalizedPattern = pattern.replace(/\\\\/g, '/').replace(/\\*{3,}/g, '**');
  const matchRelPath = normalizedPattern.includes('/');
  const wildcardGroups = (normalizedPattern.match(/\\*+/g) || []).length;
  if (wildcardGroups > 8) throw new Error('pattern has too many wildcards (max 8)');
  const globToRegex = (glob) => {
    let re = '^';
    for (let i = 0; i < glob.length; i++) {
      const ch = glob[i];
      if (ch === '*') {
        if (glob[i + 1] === '*') {
          if (glob[i + 2] === '/') {
            re += '(?:.*/)?';
            i += 2;
          } else {
            re += '.*';
            i += 1;
          }
        } else {
          re += '[^/]*';
        }
      } else if (ch === '?') {
        re += '[^/]';
      } else if ('.+^$()|[]\\\\{}'.includes(ch)) {
        re += '\\\\' + ch;
      } else {
        re += ch;
      }
    }
    return new RegExp(re + '$', caseSensitive ? '' : 'i');
  };

  const regex = globToRegex(normalizedPattern);
  const matches = [];
  let truncated = false;

  const walk = (dir, relBase, depth) => {
    if (depth > maxDepth || truncated) return;
    let entries;
    try {
      entries = fs.readdirSync(dir, { withFileTypes: true });
    } catch {
      return;
    }
    for (const entry of entries) {
      if (truncated) break;
      const name = entry.name;
      if (!includeHidden && name.startsWith('.')) continue;
      const isDir = entry.isDirectory();
      const rel = relBase ? relBase + '/' + name : name;
      if (isDir && !includeHidden && skipDirs.has(name.toLowerCase())) continue;

      const target = matchRelPath ? rel : name;
      const typeOk = kind === 'all' || (kind === 'file' && entry.isFile()) || (kind === 'directory' && isDir);
      if (typeOk && regex.test(target)) {
        matches.push({
          path: path.join(dir, name),
          relativePath: rel,
          type: isDir ? 'directory' : 'file',
        });
        if (matches.length >= maxResults) {
          truncated = true;
          break;
        }
      }
      if (isDir) walk(path.join(dir, name), rel, depth + 1);
    }
  };

  walk(rootDir, '', 1);
  return okJson({ root: rootDir, pattern, count: matches.length, truncated, matches });
}`,

  git_pull: `async function toolGitPull(args) {
  const projectPath = resolveSafePath(args.project_path);
  const remote = String(args.remote ?? 'origin').trim() || 'origin';
  const branch = String(args.branch ?? '').trim();
  const safeRef = (val, label) => {
    if (!val) return;
    if (val.startsWith('-') || /\\s/.test(val)) throw new Error('Invalid ' + label + ': ' + val);
  };
  safeRef(remote, 'remote');
  safeRef(branch, 'branch');

  const gitArgs = ['pull'];
  if (args.rebase) gitArgs.push('--rebase');
  gitArgs.push(remote);
  if (branch) gitArgs.push(branch);

  const r = await __mcpRunProcessAsync('git', gitArgs, { cwd: projectPath, timeout: 120_000 });
  const combined = ((r.stdout || '') + '\\n' + (r.stderr || '')).trim();
  if (r.status !== 0) {
    throw new Error('git pull failed: ' + (combined || 'exit ' + r.status));
  }
  return okJson({ projectPath, remote, branch: branch || null, rebase: Boolean(args.rebase), output: combined });
}`,

  git_push: `async function toolGitPush(args) {
  const projectPath = resolveSafePath(args.project_path);
  const remote = String(args.remote ?? 'origin').trim() || 'origin';
  const branch = String(args.branch ?? '').trim();
  const tag = String(args.tag ?? '').trim();
  const pushAllTags = args.push_all_tags === true;
  const safeRef = (val, label) => {
    if (!val) return;
    if (val.startsWith('-') || /\\s/.test(val)) throw new Error('Invalid ' + label + ': ' + val);
  };
  safeRef(remote, 'remote');
  safeRef(branch, 'branch');
  safeRef(tag, 'tag');

  if (tag && pushAllTags) {
    throw new Error('Specify either "tag" or "push_all_tags: true", not both');
  }

  let gitArgs;
  let mode;
  if (tag) {
    gitArgs = ['push', remote, 'refs/tags/' + tag];
    mode = 'tag';
  } else if (pushAllTags) {
    gitArgs = ['push', remote, '--tags'];
    mode = 'all_tags';
  } else {
    gitArgs = ['push', remote];
    if (branch) gitArgs.push(branch);
    mode = 'branch';
  }

  const r = await __mcpRunProcessAsync('git', gitArgs, { cwd: projectPath, timeout: 120_000 });
  const combined = ((r.stdout || '') + '\\n' + (r.stderr || '')).trim();
  if (r.status !== 0) {
    throw new Error('git push failed: ' + (combined || 'exit ' + r.status));
  }
  return okJson({ projectPath, remote, mode, branch: branch || null, tag: tag || null, output: combined });
}`,

  get_active_windows: `async function toolGetActiveWindows(args) {
  if (process.platform !== 'win32') {
    throw new Error('get_active_windows is only supported on Windows');
  }
  const filter = String(args.filter ?? '').trim();
  const parsedLimit = Number(args.limit ?? 50);
  const limit = Math.min(Math.max(Number.isFinite(parsedLimit) ? Math.trunc(parsedLimit) : 50, 1), 200);
  const psScript = [
    '$ErrorActionPreference = "Stop"',
    'Add-Type @"',
    'using System;',
    'using System.Runtime.InteropServices;',
    'public static class McpWinList {',
    '  [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left; public int Top; public int Right; public int Bottom; }',
    '  [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);',
    '  [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr hWnd);',
    '}',
    '"@',
    '$f = $env:MCP_WIN_FILTER',
    '$lim = [int]$env:MCP_WIN_LIMIT',
    '$procs = Get-Process | Where-Object { $_.MainWindowHandle -ne [IntPtr]::Zero -and $_.MainWindowTitle }',
    'if ($f) { $procs = $procs | Where-Object { $_.ProcessName -like ("*" + $f + "*") -or $_.MainWindowTitle -like ("*" + $f + "*") } }',
    '$list = foreach ($p in ($procs | Select-Object -First $lim)) {',
    '  $rect = New-Object McpWinList+RECT',
    '  [void][McpWinList]::GetWindowRect($p.MainWindowHandle, [ref]$rect)',
    '  [pscustomobject]@{',
    '    pid = $p.Id',
    '    processName = $p.ProcessName',
    '    windowTitle = $p.MainWindowTitle',
    '    minimized = [McpWinList]::IsIconic($p.MainWindowHandle)',
    '    width = [Math]::Max(0, $rect.Right - $rect.Left)',
    '    height = [Math]::Max(0, $rect.Bottom - $rect.Top)',
    '  }',
    '}',
    '@($list) | ConvertTo-Json -Compress',
  ].join('\\n');
  const r = await __mcpRunProcessAsync('powershell', ['-NoProfile', '-NonInteractive', '-Command', psScript], {
    timeout: 15_000,
    env: { ...process.env, MCP_WIN_FILTER: filter, MCP_WIN_LIMIT: String(limit) },
  });
  if (r.status !== 0) {
    throw new Error('get_active_windows failed: ' + (r.stderr || r.stdout || 'unknown error').trim());
  }
  const raw = (r.stdout || '').trim();
  let windows = [];
  if (raw) {
    const parsed = JSON.parse(raw);
    windows = Array.isArray(parsed) ? parsed : [parsed];
  }
  return okJson({ count: windows.length, windows });
}`,

  ocr_image: `async function toolOcrImage(args) {
  if (process.platform !== 'win32') {
    throw new Error('ocr_image requires Windows 10/11 built-in WinRT OCR engine');
  }
  const filePath = resolveSafePath(args.path);
  const stat = fs.statSync(filePath);
  if (!stat.isFile()) throw new Error('Not a file: ' + filePath);
  const ext = path.extname(filePath).toLowerCase();
  const allowedExts = new Set(['.png', '.jpg', '.jpeg', '.bmp', '.gif', '.tif', '.tiff', '.webp']);
  if (!allowedExts.has(ext)) {
    throw new Error('Unsupported image extension for OCR: ' + (ext || '(none)'));
  }
  const langTag = String(args.language ?? '').trim();
  const psScript = [
    '$ErrorActionPreference = "Stop"',
    'Add-Type -AssemblyName System.Runtime.WindowsRuntime',
    '$asyncTypeName = "IAsyncOperation" + [char]96 + "1"',
    '$asTaskGeneric = ([System.WindowsRuntimeSystemExtensions].GetMethods() | Where-Object { $_.Name -eq "AsTask" -and $_.GetParameters().Count -eq 1 -and $_.GetParameters()[0].ParameterType.Name -eq $asyncTypeName })[0]',
    'function Await-WinRT($op, $resultType) {',
    '  $task = $asTaskGeneric.MakeGenericMethod($resultType).Invoke($null, @($op))',
    '  $task.Wait() | Out-Null',
    '  return $task.Result',
    '}',
    '[void][Windows.Storage.StorageFile, Windows.Storage, ContentType=WindowsRuntime]',
    '[void][Windows.Graphics.Imaging.BitmapDecoder, Windows.Graphics.Imaging, ContentType=WindowsRuntime]',
    '[void][Windows.Graphics.Imaging.SoftwareBitmap, Windows.Graphics.Imaging, ContentType=WindowsRuntime]',
    '[void][Windows.Media.Ocr.OcrEngine, Windows.Media.Ocr, ContentType=WindowsRuntime]',
    '[void][Windows.Globalization.Language, Windows.Globalization, ContentType=WindowsRuntime]',
    '$imgPath = $env:MCP_OCR_PATH',
    '$langTag = $env:MCP_OCR_LANG',
    'if ($langTag) {',
    '  $lang = New-Object Windows.Globalization.Language($langTag)',
    '  $engine = [Windows.Media.Ocr.OcrEngine]::TryCreateFromLanguage($lang)',
    '} else {',
    '  $engine = [Windows.Media.Ocr.OcrEngine]::TryCreateFromUserProfileLanguages()',
    '}',
    'if (-not $engine) { throw "Windows OCR engine is unavailable for the requested language." }',
    '$file = Await-WinRT ([Windows.Storage.StorageFile]::GetFileFromPathAsync($imgPath)) ([Windows.Storage.StorageFile])',
    '$stream = Await-WinRT ($file.OpenAsync([Windows.Storage.FileAccessMode]::Read)) ([Windows.Storage.Streams.IRandomAccessStream])',
    'try {',
    '  $decoder = Await-WinRT ([Windows.Graphics.Imaging.BitmapDecoder]::CreateAsync($stream)) ([Windows.Graphics.Imaging.BitmapDecoder])',
    '  $bitmap = Await-WinRT ($decoder.GetSoftwareBitmapAsync()) ([Windows.Graphics.Imaging.SoftwareBitmap])',
    '  $res = Await-WinRT ($engine.RecognizeAsync($bitmap)) ([Windows.Media.Ocr.OcrResult])',
    '  $lines = @($res.Lines | ForEach-Object { $_.Text })',
    '  $nl = [string][char]10',
    '  @{ language = $engine.RecognizerLanguage.LanguageTag; lineCount = $lines.Count; text = ($lines -join $nl); lines = $lines } | ConvertTo-Json -Compress',
    '} finally {',
    '  if ($stream) { $stream.Dispose() }',
    '}',
  ].join('\\n');
  const r = await __mcpRunProcessAsync('powershell', ['-NoProfile', '-NonInteractive', '-Command', psScript], {
    timeout: 45_000,
    env: { ...process.env, MCP_OCR_PATH: filePath, MCP_OCR_LANG: langTag },
  });
  if (r.status !== 0) {
    throw new Error('ocr_image failed: ' + (r.stderr || r.stdout || 'unknown error').trim());
  }
  const outLines = (r.stdout || '').trim().split(/\\r?\\n/).filter(Boolean);
  const parsed = JSON.parse(outLines[outLines.length - 1] || '{}');
  return okJson({ path: filePath, ...parsed });
}`,

  fetch_url: `async function toolFetchUrl(args) {
  const url = String(args.url ?? '').trim();
  if (!/^https?:\\/\\//i.test(url)) throw new Error('Only http:// and https:// URLs are allowed');
  const parsedMaxChars = Number(args.max_chars ?? 30000);
  const maxChars = Math.min(Math.max(Number.isFinite(parsedMaxChars) ? Math.trunc(parsedMaxChars) : 30000, 1000), 100000);
  const parsedTimeout = Number(args.timeout_ms ?? 20000);
  const timeoutMs = Math.min(Math.max(Number.isFinite(parsedTimeout) ? Math.trunc(parsedTimeout) : 20000, 1000), 60000);
  const maxRawBytes = 5 * 1024 * 1024;
  const controller = new AbortController();
  const timer = setTimeout(() => controller.abort(), timeoutMs);
  try {
    const res = await fetch(url, {
      signal: controller.signal,
      redirect: 'follow',
      headers: {
        'User-Agent': 'MCPilotUI-Fetch/1.0',
        'Accept': 'text/html, text/markdown, text/plain, application/json;q=0.9, */*;q=0.8',
      },
    });
    if (!res.ok) throw new Error('HTTP ' + res.status + ' ' + res.statusText);
    const contentType = res.headers.get('content-type') || '';
    const chunks = [];
    let keptBytes = 0;
    let byteTruncated = false;
    if (res.body && typeof res.body.getReader === 'function') {
      const reader = res.body.getReader();
      try {
        while (true) {
          const { done, value } = await reader.read();
          if (done) break;
          if (keptBytes + value.byteLength > maxRawBytes) {
            const remain = maxRawBytes - keptBytes;
            if (remain > 0) {
              chunks.push(Buffer.from(value.buffer, value.byteOffset, remain));
              keptBytes += remain;
            }
            byteTruncated = true;
            await reader.cancel().catch(() => {});
            break;
          }
          chunks.push(Buffer.from(value.buffer, value.byteOffset, value.byteLength));
          keptBytes += value.byteLength;
        }
      } finally {
        reader.releaseLock();
      }
    }
    const raw = new TextDecoder('utf-8', { fatal: false }).decode(Buffer.concat(chunks, keptBytes));

    const decodeEntities = (s) =>
      s.replace(/&#x([0-9a-f]+);|&#([0-9]+);|&(nbsp|amp|lt|gt|quot|apos);/gi, (m, hex, dec, named) => {
        if (hex || dec) {
          const cp = parseInt(hex || dec, hex ? 16 : 10);
          return Number.isInteger(cp) && cp >= 0 && cp <= 0x10ffff ? String.fromCodePoint(cp) : m;
        }
        const map = { nbsp: ' ', amp: '&', lt: '<', gt: '>', quot: '"', apos: "'" };
        return map[named.toLowerCase()] ?? m;
      });

    let title = '';
    let markdown = raw;
    if (/html/i.test(contentType) || /<html|<body|<head/i.test(raw.slice(0, 1024))) {
      const bt = String.fromCharCode(96);
      const fence = bt + bt + bt;
      const titleMatch = raw.match(/<title[^>]*>([\\s\\S]*?)<\\/title>/i);
      if (titleMatch) title = decodeEntities(titleMatch[1].replace(/\\s+/g, ' ').trim());

      let html = raw
        .replace(/<!--[\\s\\S]*?-->/g, '')
        .replace(/<(script|style|noscript|svg|template|iframe)[^>]*>[\\s\\S]*?<\\/\\1>/gi, '');

      const mainMatch = html.match(/<(main|article)[^>]*>([\\s\\S]*?)<\\/\\1>/i);
      if (mainMatch) html = mainMatch[2];

      html = html
        .replace(/<pre[^>]*>\\s*<code[^>]*>([\\s\\S]*?)<\\/code>\\s*<\\/pre>/gi, (_, c) => '\\n\\n' + fence + '\\n' + c.replace(/<[^>]+>/g, '') + '\\n' + fence + '\\n\\n')
        .replace(/<code[^>]*>([\\s\\S]*?)<\\/code>/gi, (_, c) => bt + c.replace(/<[^>]+>/g, '').trim() + bt)
        .replace(/<h([1-6])[^>]*>([\\s\\S]*?)<\\/h\\1>/gi, (_, lvl, txt) => '\\n\\n' + '#'.repeat(Number(lvl)) + ' ' + txt.replace(/<[^>]+>/g, '').replace(/\\s+/g, ' ').trim() + '\\n\\n')
        .replace(/<a[^>]+href=["']([^"']+)["'][^>]*>([\\s\\S]*?)<\\/a>/gi, (_, href, txt) => {
          const label = txt.replace(/<[^>]+>/g, '').replace(/\\s+/g, ' ').trim();
          return label ? '[' + label + '](' + href + ')' : href;
        })
        .replace(/<li[^>]*>([\\s\\S]*?)<\\/li>/gi, (_, txt) => '\\n- ' + txt.replace(/<[^>]+>/g, '').replace(/\\s+/g, ' ').trim())
        .replace(/<blockquote[^>]*>([\\s\\S]*?)<\\/blockquote>/gi, (_, txt) => '\\n> ' + txt.replace(/<[^>]+>/g, '').replace(/\\s+/g, ' ').trim() + '\\n')
        .replace(/<(strong|b)[^>]*>([\\s\\S]*?)<\\/\\1>/gi, (_, _t, txt) => '**' + txt.replace(/<[^>]+>/g, '').trim() + '**')
        .replace(/<(em|i)[^>]*>([\\s\\S]*?)<\\/\\1>/gi, (_, _t, txt) => '*' + txt.replace(/<[^>]+>/g, '').trim() + '*')
        .replace(/<br\\s*\\/?>/gi, '\\n')
        .replace(/<hr\\s*\\/?>/gi, '\\n\\n---\\n\\n')
        .replace(/<\\/(p|div|section|header|footer|tr|ul|ol|table)>/gi, '\\n\\n')
        .replace(/<t[dh][^>]*>/gi, ' | ')
        .replace(/<[^>]+>/g, '');

      markdown = decodeEntities(html)
        .replace(/[ \\t]+\\n/g, '\\n')
        .replace(/\\n{3,}/g, '\\n\\n')
        .trim();
    }

    const truncated = byteTruncated || markdown.length > maxChars;
    return okJson({
      url: res.url,
      status: res.status,
      contentType,
      title,
      truncated,
      markdown: markdown.length > maxChars ? markdown.slice(0, maxChars) : markdown,
    });
  } finally {
    clearTimeout(timer);
  }
}`,

  manage_env_var: `async function toolManageEnvVar(args) {
  const source = String(args.source ?? 'dotenv').trim().toLowerCase();
  if (!['dotenv', 'process'].includes(source)) {
    throw new Error('source must be "dotenv" or "process"');
  }
  const filter = String(args.filter ?? '').trim().toLowerCase();
  const keysFilter = Array.isArray(args.keys)
    ? new Set(args.keys.map((k) => String(k).trim().toUpperCase()).filter(Boolean))
    : null;
  const revealNonSensitive = args.reveal_non_sensitive !== false;
  const sensitiveRe = /(TOKEN|SECRET|PASSWORD|PASSWD|PASS|API_?KEY|PRIVATE_?KEY|ACCESS_?KEY|AUTH|CREDENTIAL|COOKIE|SESSION|CERT|SIGNING|JWT|BEARER|DATABASE_URL|CONNECTION_STRING)/i;

  const maskValue = (val) => {
    const s = String(val ?? '').trim();
    if (s.length < 12) return '****';
    return '****' + s.slice(-4);
  };

  const pairs = [];
  let resolvedPath = null;

  if (source === 'dotenv') {
    if (!args.env_path || !String(args.env_path).trim()) {
      throw new Error('env_path is required when source="dotenv"');
    }
    resolvedPath = resolveSafePath(args.env_path);
    const stat = fs.statSync(resolvedPath);
    if (!stat.isFile()) throw new Error('Not a file: ' + resolvedPath);
    const lines = fs.readFileSync(resolvedPath, 'utf8').split(/\\r?\\n/);
    for (const rawLine of lines) {
      const line = rawLine.trim();
      if (!line || line.startsWith('#') || !line.includes('=')) continue;
      const idx = line.indexOf('=');
      const k = line.slice(0, idx).trim();
      const v = line.slice(idx + 1).trim().replace(/^["']|["']$/g, '');
      if (k) pairs.push([k, v]);
    }
  } else {
    for (const [k, v] of Object.entries(process.env)) {
      pairs.push([k, v ?? '']);
    }
    pairs.sort((a, b) => a[0].localeCompare(b[0]));
  }

  const variables = [];
  for (const [k, v] of pairs) {
    if (keysFilter && !keysFilter.has(k.toUpperCase())) continue;
    if (filter && !k.toLowerCase().includes(filter)) continue;
    const isSensitive = sensitiveRe.test(k);
    const shouldMask = isSensitive || !revealNonSensitive;
    variables.push({
      key: k,
      value: shouldMask ? maskValue(v) : v,
      masked: shouldMask,
      sensitive: isSensitive,
    });
  }

  return okJson({ source, envPath: resolvedPath, count: variables.length, variables });
}`,
};

const ENTRY_MAP = {
  download_file: `  {
    name: 'download_file',
    description: 'Download a file from an http/https URL into a path inside ALLOWED_ROOTS (max 50 MB).',
    inputSchema: {
      type: 'object',
      properties: {
        url: { type: 'string', description: 'Source http:// or https:// URL' },
        path: { type: 'string', description: 'Destination file path inside ALLOWED_ROOTS' },
      },
      required: ['url', 'path'],
      additionalProperties: false,
    },
    handler: toolDownloadFile,
  },`,

  zip_directory: `  {
    name: 'zip_directory',
    description: 'Archive a folder inside ALLOWED_ROOTS into a .zip file.',
    inputSchema: {
      type: 'object',
      properties: {
        source_path: { type: 'string', description: 'Directory path to archive inside ALLOWED_ROOTS' },
        destination_zip: { type: 'string', description: 'Output .zip file path inside ALLOWED_ROOTS' },
      },
      required: ['source_path', 'destination_zip'],
      additionalProperties: false,
    },
    handler: toolZipDirectory,
  },`,

  unzip_file: `  {
    name: 'unzip_file',
    description: 'Extract a .zip archive into a directory inside ALLOWED_ROOTS.',
    inputSchema: {
      type: 'object',
      properties: {
        zip_path: { type: 'string', description: 'Path to .zip file inside ALLOWED_ROOTS' },
        destination_dir: { type: 'string', description: 'Destination directory inside ALLOWED_ROOTS' },
      },
      required: ['zip_path', 'destination_dir'],
      additionalProperties: false,
    },
    handler: toolUnzipFile,
  },`,

  sqlite_query: `  {
    name: 'sqlite_query',
    description: 'Run a read-only SQL query (SELECT/PRAGMA/EXPLAIN/WITH) on a .db or .sqlite file inside ALLOWED_ROOTS.',
    inputSchema: {
      type: 'object',
      properties: {
        db_path: { type: 'string', description: 'Path to SQLite database inside ALLOWED_ROOTS' },
        query: { type: 'string', description: 'Read-only SQL query to execute' },
        max_rows: { type: 'integer', description: 'Maximum rows to return (default 200, max 1000)' },
      },
      required: ['db_path', 'query'],
      additionalProperties: false,
    },
    handler: toolSqliteQuery,
  },`,

  http_request: `  {
    name: 'http_request',
    description: 'Send a raw HTTP/HTTPS request to JSON/REST API endpoints (supports GET/POST/PUT/PATCH/DELETE, custom headers, and body) and return status, headers, and raw body. For reading web pages or HTML documentation, use fetch_url instead.',
    inputSchema: {
      type: 'object',
      properties: {
        url: { type: 'string', description: 'Target http:// or https:// API endpoint URL' },
        method: { type: 'string', description: 'HTTP method (default GET)' },
        headers: { type: 'object', description: 'Optional request headers map' },
        body: { type: 'string', description: 'Optional request body for POST/PUT/PATCH' },
        timeout_ms: { type: 'integer', description: 'Timeout in milliseconds (default 15000, max 60000)' },
      },
      required: ['url'],
      additionalProperties: false,
    },
    handler: toolHttpRequest,
  },`,

  git_commit: `  {
    name: 'git_commit',
    description: 'Stage and commit changes in a Git repository inside ALLOWED_ROOTS.',
    inputSchema: {
      type: 'object',
      properties: {
        project_path: { type: 'string', description: 'Git repository path inside ALLOWED_ROOTS' },
        message: { type: 'string', description: 'Commit message' },
        files: { type: 'array', items: { type: 'string' }, description: 'Optional list of specific files to stage' },
        stage_all: { type: 'boolean', description: 'Stage all changes with git add -A when files is empty (default true)' },
      },
      required: ['project_path', 'message'],
      additionalProperties: false,
    },
    handler: toolGitCommit,
  },`,

  move_file: `  {
    name: 'move_file',
    description: 'Move or rename a file or folder inside ALLOWED_ROOTS (supports cross-drive moves).',
    inputSchema: {
      type: 'object',
      properties: {
        source_path: { type: 'string', description: 'Existing file or folder path inside ALLOWED_ROOTS' },
        destination_path: { type: 'string', description: 'New file or folder path inside ALLOWED_ROOTS' },
        overwrite: { type: 'boolean', description: 'Replace destination if it already exists (default false)' },
      },
      required: ['source_path', 'destination_path'],
      additionalProperties: false,
    },
    handler: toolMoveFile,
  },`,

  copy_file: `  {
    name: 'copy_file',
    description: 'Copy a file or folder recursively inside ALLOWED_ROOTS.',
    inputSchema: {
      type: 'object',
      properties: {
        source_path: { type: 'string', description: 'Source file or folder path inside ALLOWED_ROOTS' },
        destination_path: { type: 'string', description: 'Destination path inside ALLOWED_ROOTS' },
        overwrite: { type: 'boolean', description: 'Overwrite existing destination (default false)' },
      },
      required: ['source_path', 'destination_path'],
      additionalProperties: false,
    },
    handler: toolCopyFile,
  },`,

  file_info: `  {
    name: 'file_info',
    description: 'Inspect file/folder metadata inside ALLOWED_ROOTS (size, timestamps, SHA-256 hash, binary check, line count).',
    inputSchema: {
      type: 'object',
      properties: {
        path: { type: 'string', description: 'File or folder path inside ALLOWED_ROOTS' },
      },
      required: ['path'],
      additionalProperties: false,
    },
    handler: toolFileInfo,
  },`,

  git_log: `  {
    name: 'git_log',
    description: 'Show recent Git commit history in a repository inside ALLOWED_ROOTS.',
    inputSchema: {
      type: 'object',
      properties: {
        project_path: { type: 'string', description: 'Git repository path inside ALLOWED_ROOTS' },
        limit: { type: 'integer', description: 'Number of commits to return (default 20, max 100)' },
        branch: { type: 'string', description: 'Optional branch or ref name' },
        file_path: { type: 'string', description: 'Optional relative file path to filter history' },
        include_stats: { type: 'boolean', description: 'Include shortstat summary per commit (default false)' },
      },
      required: ['project_path'],
      additionalProperties: false,
    },
    handler: toolGitLog,
  },`,

  git_branch: `  {
    name: 'git_branch',
    description: 'List, create, checkout, or safely delete (-d) local Git branches inside ALLOWED_ROOTS.',
    inputSchema: {
      type: 'object',
      properties: {
        project_path: { type: 'string', description: 'Git repository path inside ALLOWED_ROOTS' },
        action: { type: 'string', enum: ['list', 'create', 'checkout', 'delete'], description: 'Branch action (default list)' },
        name: { type: 'string', description: 'Branch name (required for create, checkout, delete)' },
        start_point: { type: 'string', description: 'Optional base branch/commit for create' },
      },
      required: ['project_path'],
      additionalProperties: false,
    },
    handler: toolGitBranch,
  },`,

  read_image: `  {
    name: 'read_image',
    description: 'Read a local image file (.png/.jpg/.webp/.gif/.bmp/.ico/.svg, max 10 MB) inside ALLOWED_ROOTS and return MCP image content.',
    inputSchema: {
      type: 'object',
      properties: {
        path: { type: 'string', description: 'Image file path inside ALLOWED_ROOTS' },
      },
      required: ['path'],
      additionalProperties: false,
    },
    handler: toolReadImage,
  },`,

  capture_window: `  {
    name: 'capture_window',
    description: 'Capture a PNG screenshot of a Windows application window (by process_name or window_title) or primary screen into ALLOWED_ROOTS.',
    inputSchema: {
      type: 'object',
      properties: {
        output_path: { type: 'string', description: 'Destination .png path inside ALLOWED_ROOTS' },
        process_name: { type: 'string', description: 'Optional partial process name (e.g. MCPilotUI)' },
        window_title: { type: 'string', description: 'Optional partial window title' },
      },
      required: ['output_path'],
      additionalProperties: false,
    },
    handler: toolCaptureWindow,
  },`,

  check_port: `  {
    name: 'check_port',
    description: 'Check if a local TCP port is in use and identify the listening process PID and name.',
    inputSchema: {
      type: 'object',
      properties: {
        port: { type: 'integer', description: 'TCP port number (1-65535)' },
        host: { type: 'string', description: 'Host to probe (default 127.0.0.1)' },
      },
      required: ['port'],
      additionalProperties: false,
    },
    handler: toolCheckPort,
  },`,

  kill_process_on_port: `  {
    name: 'kill_process_on_port',
    description: 'Stop process(es) listening on a local TCP port (1024-65535) on Windows; skips protected system processes and the MCP server itself.',
    inputSchema: {
      type: 'object',
      properties: {
        port: { type: 'integer', description: 'Target local TCP port number (1024-65535)' },
        force: { type: 'boolean', description: 'Force-stop hung processes with Stop-Process -Force (default false)' },
        dry_run: { type: 'boolean', description: 'Preview matching processes without stopping them (default false)' },
      },
      required: ['port'],
      additionalProperties: false,
    },
    handler: toolKillProcessOnPort,
  },`,

  search_files: `  {
    name: 'search_files',
    description: 'Find files or folders by filename or path glob pattern (e.g. "*.cs", "*ViewModel*", "src/**/*.axaml") inside ALLOWED_ROOTS. Matches names/paths only; use search_code to search text inside files.',
    inputSchema: {
      type: 'object',
      properties: {
        path: { type: 'string', description: 'Root directory inside ALLOWED_ROOTS to search' },
        pattern: { type: 'string', description: 'Glob pattern matching filename or relative path (supports *, **, ?)' },
        type: { type: 'string', enum: ['all', 'file', 'directory'], description: 'Entry type filter (default all)' },
        case_sensitive: { type: 'boolean', description: 'Case-sensitive match (default false)' },
        include_hidden: { type: 'boolean', description: 'Include dotfiles and build folders like node_modules/bin/obj (default false)' },
        max_depth: { type: 'integer', description: 'Max recursion depth (default 8, max 20)' },
        max_results: { type: 'integer', description: 'Maximum matches to return (default 200, max 1000)' },
      },
      required: ['path', 'pattern'],
      additionalProperties: false,
    },
    handler: toolSearchFiles,
  },`,

  git_pull: `  {
    name: 'git_pull',
    description: 'Pull latest changes from a Git remote into a local repository inside ALLOWED_ROOTS.',
    inputSchema: {
      type: 'object',
      properties: {
        project_path: { type: 'string', description: 'Git repository path inside ALLOWED_ROOTS' },
        remote: { type: 'string', description: 'Remote name (default origin)' },
        branch: { type: 'string', description: 'Optional branch name' },
        rebase: { type: 'boolean', description: 'Use --rebase when pulling (default false)' },
      },
      required: ['project_path'],
      additionalProperties: false,
    },
    handler: toolGitPull,
  },`,

  git_push: `  {
    name: 'git_push',
    description: 'Push local commits or a specific tag to a Git remote inside ALLOWED_ROOTS. Never force-pushes; --tags only runs if push_all_tags is explicitly set to true.',
    inputSchema: {
      type: 'object',
      properties: {
        project_path: { type: 'string', description: 'Git repository path inside ALLOWED_ROOTS' },
        remote: { type: 'string', description: 'Remote name (default origin)' },
        branch: { type: 'string', description: 'Optional branch name to push (ignored when pushing tags)' },
        tag: { type: 'string', description: 'Optional single tag name to push safely (e.g. v1.0.0)' },
        push_all_tags: { type: 'boolean', description: 'Explicitly push all local tags with --tags (default false)' },
      },
      required: ['project_path'],
      additionalProperties: false,
    },
    handler: toolGitPush,
  },`,

  get_active_windows: `  {
    name: 'get_active_windows',
    description: 'List currently open visible Windows application windows (PID, processName, windowTitle, size).',
    inputSchema: {
      type: 'object',
      properties: {
        filter: { type: 'string', description: 'Optional substring filter matching processName or windowTitle' },
        limit: { type: 'integer', description: 'Maximum windows to return (default 50, max 200)' },
      },
      additionalProperties: false,
    },
    handler: toolGetActiveWindows,
  },`,

  ocr_image: `  {
    name: 'ocr_image',
    description: 'Extract text from a local image inside ALLOWED_ROOTS using Windows 10/11 built-in WinRT OCR engine (zero-dependency).',
    inputSchema: {
      type: 'object',
      properties: {
        path: { type: 'string', description: 'Image file path inside ALLOWED_ROOTS' },
        language: { type: 'string', description: 'Optional BCP-47 language tag (e.g. en-US); defaults to user profile languages' },
      },
      required: ['path'],
      additionalProperties: false,
    },
    handler: toolOcrImage,
  },`,

  fetch_url: `  {
    name: 'fetch_url',
    description: 'Read a web page or HTML documentation URL (GET read-only) and convert HTML to clean Markdown. For JSON/REST API endpoints or POST/PUT/DELETE requests, use http_request instead.',
    inputSchema: {
      type: 'object',
      properties: {
        url: { type: 'string', description: 'Target http:// or https:// web page or documentation URL' },
        max_chars: { type: 'integer', description: 'Maximum output characters (default 30000, max 100000)' },
        timeout_ms: { type: 'integer', description: 'Timeout in milliseconds (default 20000, max 60000)' },
      },
      required: ['url'],
      additionalProperties: false,
    },
    handler: toolFetchUrl,
  },`,

  manage_env_var: `  {
    name: 'manage_env_var',
    description: 'Inspect .env file keys inside ALLOWED_ROOTS or process environment variables with automatic masking of sensitive values.',
    inputSchema: {
      type: 'object',
      properties: {
        source: { type: 'string', enum: ['dotenv', 'process'], description: 'Read from a .env file or process.env (default dotenv)' },
        env_path: { type: 'string', description: 'Path to .env file inside ALLOWED_ROOTS (required when source="dotenv")' },
        filter: { type: 'string', description: 'Optional case-insensitive substring filter on variable name' },
        keys: { type: 'array', items: { type: 'string' }, description: 'Optional exact list of variable names to return' },
        reveal_non_sensitive: { type: 'boolean', description: 'Show non-sensitive values in plain text (default true; sensitive values are always masked)' },
      },
      additionalProperties: false,
    },
    handler: toolManageEnvVar,
  },`,
};

const toolsPath = path.join(repoPath, 'src', 'tools.mjs');
const originalSrc = fs.readFileSync(toolsPath, 'utf8');
const eol = originalSrc.includes('\r\n') ? '\r\n' : '\n';
const toEol = (s) => s.replace(/\r?\n/g, eol);

const H_START = '// === MCP_PILOT_OPTIONAL_HANDLERS_START ===';
const H_END = '// === MCP_PILOT_OPTIONAL_HANDLERS_END ===';
const E_START = '  // === MCP_PILOT_OPTIONAL_ENTRIES_START ===';
const E_END = '  // === MCP_PILOT_OPTIONAL_ENTRIES_END ===';

const stripBlock = (src, startMarker, endMarker) => {
  const esc = (s) => s.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
  const re = new RegExp(`(\\r?\\n)?${esc(startMarker)}[\\s\\S]*?${esc(endMarker)}(\\r?\\n)?`, 'g');
  return src.replace(re, () => eol);
};

let updated = stripBlock(originalSrc, H_START, H_END);
updated = stripBlock(updated, E_START, E_END);

const PROCESS_TOOLS = new Set([
  'zip_directory',
  'unzip_file',
  'git_commit',
  'git_log',
  'git_branch',
  'capture_window',
  'check_port',
  'kill_process_on_port',
  'git_pull',
  'git_push',
  'get_active_windows',
  'ocr_image',
]);

const PROCESS_HELPER = `async function __mcpRunProcessAsync(cmd, args, opts = {}) {
  const { spawn } = await import('node:child_process');
  return await new Promise((resolve, reject) => {
    const timeoutMs = Number.isFinite(opts.timeout) && opts.timeout > 0 ? opts.timeout : 60_000;
    const child = spawn(cmd, args, {
      cwd: opts.cwd,
      env: opts.env,
      windowsHide: true,
      stdio: ['ignore', 'pipe', 'pipe'],
    });
    const maxCap = 4 * 1024 * 1024;
    let stdout = '';
    let stderr = '';
    let timedOut = false;
    let settled = false;
    const finish = (err, res) => {
      if (settled) return;
      settled = true;
      clearTimeout(timer);
      if (err) reject(err);
      else resolve(res);
    };
    const timer = setTimeout(() => {
      timedOut = true;
      try { child.kill(); } catch {}
      finish(null, {
        status: -1,
        stdout,
        stderr: (stderr ? stderr + '\\n' : '') + 'Process timed out after ' + timeoutMs + 'ms',
        timedOut: true,
      });
    }, timeoutMs);
    child.stdout.setEncoding('utf8');
    child.stderr.setEncoding('utf8');
    child.stdout.on('data', (chunk) => {
      if (stdout.length < maxCap) stdout += chunk.slice(0, maxCap - stdout.length);
    });
    child.stderr.on('data', (chunk) => {
      if (stderr.length < maxCap) stderr += chunk.slice(0, maxCap - stderr.length);
    });
    child.on('error', (err) => finish(err));
    child.on('close', (code) => finish(null, { status: code ?? -1, stdout, stderr, timedOut }));
  });
}`;

if (requested.length > 0) {
  const handlerParts = [];
  if (requested.some((t) => PROCESS_TOOLS.has(t))) {
    handlerParts.push(PROCESS_HELPER);
  }
  for (const t of requested) {
    handlerParts.push(HANDLER_MAP[t]);
  }
  const handlersBlock = toEol(
    `${H_START}\n${handlerParts.join('\n\n')}\n${H_END}\n`
  );
  const entriesBlock = toEol(
    `${E_START}\n${requested.map((t) => ENTRY_MAP[t]).join('\n\n')}\n${E_END}\n`
  );

  const toolsAnchorRe = /(\r?\n)export const TOOLS = \[/;
  if (!toolsAnchorRe.test(updated)) {
    console.log(JSON.stringify({
      ok: false,
      changed: false,
      enabledTools: [],
      toolsCount: 0,
      detail: 'Cannot patch optional tools: anchor "export const TOOLS" not found in src/tools.mjs.',
    }));
    process.exit(0);
  }
  updated = updated.replace(toolsAnchorRe, (_, nl) => nl + handlersBlock + 'export const TOOLS = [');

  const entriesAnchorRe = /^  \{\r?\n    name: 'list_antigravity_sessions',/m;
  if (entriesAnchorRe.test(updated)) {
    updated = updated.replace(entriesAnchorRe, (m) => entriesBlock + m);
  } else {
    const fallbackRe = /\r?\n\];(\r?\n)+export const TOOL_MAP/;
    if (!fallbackRe.test(updated)) {
      console.log(JSON.stringify({
        ok: false,
        changed: false,
        enabledTools: [],
        toolsCount: 0,
        detail: 'Cannot patch optional tools: tool-list anchor not found in src/tools.mjs.',
      }));
      process.exit(0);
    }
    updated = updated.replace(fallbackRe, (m) => {
      const tail = m.slice(m.indexOf('export const TOOL_MAP'));
      return eol + entriesBlock + '];' + eol + eol + tail;
    });
  }
}

if (updated === originalSrc) {
  const count = (originalSrc.match(/name:\s*'[a-z_]+'/g) || []).length;
  console.log(JSON.stringify({
    ok: true,
    changed: false,
    enabledTools: requested,
    toolsCount: count,
    detail: requested.length === 0
      ? 'No optional tools enabled. Nothing changed (' + count + ' tools in src/tools.mjs).'
      : 'Optional tools already up to date (' + requested.join(', ') + '). Tools in src/tools.mjs: ' + count + '.',
  }));
  process.exit(0);
}

fs.copyFileSync(toolsPath, toolsPath + '.opt.bak');
fs.writeFileSync(toolsPath, updated, 'utf8');

const check = spawnSync(process.execPath, ['--check', toolsPath], { encoding: 'utf8' });
if (check.status !== 0) {
  fs.copyFileSync(toolsPath + '.opt.bak', toolsPath);
  console.log(JSON.stringify({
    ok: false,
    changed: false,
    enabledTools: [],
    toolsCount: 0,
    detail: 'Optional tools patch failed syntax check, original restored: ' + (check.stderr || check.stdout || 'node --check failed').trim(),
  }));
  process.exit(0);
}

const finalCount = (fs.readFileSync(toolsPath, 'utf8').match(/name:\s*'[a-z_]+'/g) || []).length;
console.log(JSON.stringify({
  ok: true,
  changed: true,
  enabledTools: requested,
  toolsCount: finalCount,
  detail: requested.length === 0
    ? 'All optional tools removed from src/tools.mjs. Tools in server: ' + finalCount + '.'
    : 'Optional tools applied (' + requested.join(', ') + '). Tools in src/tools.mjs: ' + finalCount + '.',
}));
