// apply-15-tool-patch.mjs — patch 15-tool bawaan untuk antigravity-gemini-mcp.
// Jalankan: node apply-15-tool-patch.mjs <repoPath>
// Menambahkan 5 write tools (write_file, edit_file, delete_file, delete_directory, create_directory)
// dan auto-load AGENTS.md ke instruksi server secara idempotent & aman dengan backup *.bak.

import fs from 'node:fs';
import path from 'node:path';
import { spawnSync } from 'node:child_process';

const repoPath = process.argv[2];
if (!repoPath || !fs.existsSync(path.join(repoPath, 'src', 'tools.mjs'))) {
  console.log(JSON.stringify({
    changed: false,
    alreadyPatched: false,
    toolsCount: 0,
    detail: 'Not an MCP repo: src/tools.mjs not found in ' + (repoPath || '(empty)'),
  }));
  process.exit(0);
}

const toolsPath = path.join(repoPath, 'src', 'tools.mjs');
const serverPath = path.join(repoPath, 'src', 'server.mjs');
const toolsSrc = fs.readFileSync(toolsPath, 'utf8');

const WRITE_TOOLS = ['write_file', 'edit_file', 'delete_file', 'delete_directory', 'create_directory'];
const alreadyPatched = WRITE_TOOLS.every((t) => toolsSrc.includes(`name: '${t}'`));
if (alreadyPatched) {
  const count = (toolsSrc.match(/name:\s*'[a-z_]+'/g) || []).length;
  console.log(JSON.stringify({
    changed: false,
    alreadyPatched: true,
    toolsCount: count,
    detail: '15-tool patch already applied (' + count + ' tools found in src/tools.mjs). Nothing changed.',
  }));
  process.exit(0);
}

const HANDLERS = `
async function toolWriteFile(args) {
  const filePath = resolveSafePath(args.path);
  const content = String(args.content ?? '');
  fs.mkdirSync(path.dirname(filePath), { recursive: true });
  fs.writeFileSync(filePath, content, 'utf8');
  return okJson({ written: filePath, bytes: Buffer.byteLength(content, 'utf8') });
}

async function toolEditFile(args) {
  const filePath = resolveSafePath(args.path);
  const oldText = String(args.old_text ?? '');
  const newText = String(args.new_text ?? '');
  if (!oldText) throw new Error('old_text is required');
  const raw = fs.readFileSync(filePath, 'utf8');
  const occurrences = raw.split(oldText).length - 1;
  if (occurrences === 0) throw new Error('old_text not found in ' + filePath);
  if (occurrences > 1) throw new Error('old_text matches ' + occurrences + ' times in ' + filePath + ' - be more specific');
  fs.writeFileSync(filePath, raw.replace(oldText, () => newText), 'utf8');
  return okJson({ edited: filePath });
}

async function toolDeleteFile(args) {
  const filePath = resolveSafePath(args.path);
  const stat = fs.statSync(filePath);
  if (!stat.isFile()) throw new Error('Not a file: ' + filePath);
  fs.unlinkSync(filePath);
  return okJson({ deleted: filePath });
}

async function toolDeleteDirectory(args) {
  const dirPath = resolveSafePath(args.path);
  const normPath = (p) => {
    const resolved = path.resolve(p);
    return process.platform === 'win32' ? resolved.toLowerCase() : resolved;
  };
  if (config.allowedRoots.some((r) => normPath(r) === normPath(dirPath))) {
    throw new Error('Refusing to delete an allowed root itself: ' + dirPath);
  }
  const stat = fs.statSync(dirPath);
  if (!stat.isDirectory()) throw new Error('Not a directory: ' + dirPath);
  fs.rmSync(dirPath, { recursive: true, force: true });
  return okJson({ deleted: dirPath });
}

async function toolCreateDirectory(args) {
  const dirPath = resolveSafePath(args.path);
  fs.mkdirSync(dirPath, { recursive: true });
  return okJson({ created: dirPath });
}
`;

const ENTRIES = `
  {
    name: 'write_file',
    description: 'Create a new file or overwrite an existing file inside ALLOWED_ROOTS. Creates parent folders as needed.',
    inputSchema: {
      type: 'object',
      properties: {
        path: { type: 'string', description: 'Target file path inside ALLOWED_ROOTS' },
        content: { type: 'string', description: 'Full file content to write' },
      },
      required: ['path', 'content'],
      additionalProperties: false,
    },
    handler: toolWriteFile,
  },

  {
    name: 'edit_file',
    description: 'Replace one exact piece of text in a file (old_text must match exactly once).',
    inputSchema: {
      type: 'object',
      properties: {
        path: { type: 'string', description: 'Target file path inside ALLOWED_ROOTS' },
        old_text: { type: 'string', description: 'Exact text to replace (must occur exactly once)' },
        new_text: { type: 'string', description: 'Replacement text' },
      },
      required: ['path', 'old_text', 'new_text'],
      additionalProperties: false,
    },
    handler: toolEditFile,
  },

  {
    name: 'delete_file',
    description: 'Delete a single file inside ALLOWED_ROOTS.',
    inputSchema: {
      type: 'object',
      properties: {
        path: { type: 'string', description: 'File path to delete inside ALLOWED_ROOTS' },
      },
      required: ['path'],
      additionalProperties: false,
    },
    handler: toolDeleteFile,
  },

  {
    name: 'delete_directory',
    description: 'Delete a directory and everything in it, inside ALLOWED_ROOTS. Refuses to delete an allowed root itself.',
    inputSchema: {
      type: 'object',
      properties: {
        path: { type: 'string', description: 'Directory path to delete inside ALLOWED_ROOTS' },
      },
      required: ['path'],
      additionalProperties: false,
    },
    handler: toolDeleteDirectory,
  },

  {
    name: 'create_directory',
    description: 'Create a directory (including parents) inside ALLOWED_ROOTS.',
    inputSchema: {
      type: 'object',
      properties: {
        path: { type: 'string', description: 'Directory path to create inside ALLOWED_ROOTS' },
      },
      required: ['path'],
      additionalProperties: false,
    },
    handler: toolCreateDirectory,
  },
`;

const eol = toolsSrc.includes('\r\n') ? '\r\n' : '\n';
const toEol = (s) => s.replace(/\r?\n/g, eol);
const handlersEol = toEol(HANDLERS);
const entriesEol = toEol(ENTRIES);

const toolsAnchorRe = /(\r?\n)export const TOOLS = \[/;
if (!toolsAnchorRe.test(toolsSrc)) {
  console.log(JSON.stringify({
    changed: false,
    alreadyPatched: false,
    toolsCount: 0,
    detail: 'Cannot patch: anchor "export const TOOLS" not found in src/tools.mjs. Nothing changed.',
  }));
  process.exit(0);
}
let patchedTools = toolsSrc.replace(toolsAnchorRe, (_, nl) => nl + handlersEol + 'export const TOOLS = [');

const entriesAnchorRe = /^  \{\r?\n    name: 'list_antigravity_sessions',/m;
if (entriesAnchorRe.test(patchedTools)) {
  patchedTools = patchedTools.replace(entriesAnchorRe, (m) => entriesEol + m);
} else {
  const fallbackRe = /\r?\n\];(\r?\n)+export const TOOL_MAP/;
  if (!fallbackRe.test(patchedTools)) {
    console.log(JSON.stringify({
      changed: false,
      alreadyPatched: false,
      toolsCount: 0,
      detail: 'Cannot patch: tool-list anchor not found in src/tools.mjs. Nothing changed.',
    }));
    process.exit(0);
  }
  patchedTools = patchedTools.replace(fallbackRe, (m) => {
    const tail = m.slice(m.indexOf('export const TOOL_MAP'));
    return eol + entriesEol + '];' + eol + eol + tail;
  });
}

let patchedServer = null;
if (fs.existsSync(serverPath)) {
  const serverSrc = fs.readFileSync(serverPath, 'utf8');
  if (!serverSrc.includes('write_file')) {
    const baseInstructions =
      "'You are the planning, code review, and QA partner for Antigravity.app. Use list_projects/list_files/read_file/search_code to inspect code and design plans, write_plan_file to save implementation specs (e.g. PLAN.md) for Antigravity.app to implement, and git_status/git_diff/run_tests to review and verify changes made in Antigravity.app.'";
    if (serverSrc.includes(baseInstructions)) {
      patchedServer = serverSrc
        .replace(
          "import http from 'node:http';",
          "import fs from 'node:fs';\n\nimport http from 'node:http';\n\nimport path from 'node:path';"
        )
        .replace(baseInstructions, 'buildInstructions()')
        .replace(
          'async function handleJsonRpcMessage(msg) {',
          `function buildInstructions() {
  const base =
    'You are a full coding partner inside ALLOWED_ROOTS (' +
    config.allowedRoots.join(', ') +
    '). Use list_projects/list_files/read_file/search_code to inspect code, write_file/edit_file/create_directory to create and edit code, delete_file/delete_directory to remove files and folders, write_plan_file to save plans, and git_status/git_diff/run_tests to review, test, commit and push changes. You may only access paths inside ALLOWED_ROOTS; all file tools enforce this. Always follow the project instructions in AGENTS.md below.';
  let agents = '';
  for (const root of config.allowedRoots) {
    try {
      const p = path.join(root, 'AGENTS.md');
      if (fs.existsSync(p)) {
        agents = fs.readFileSync(p, 'utf8');
        break;
      }
    } catch {
      // Abaikan file AGENTS.md yang tidak dapat dibaca
    }
  }
  return agents
    ? base + '\\n\\n---\\nProject instructions from AGENTS.md (always follow this):\\n' + agents
    : base;
}

async function handleJsonRpcMessage(msg) {`
        );
    }
  }
}

fs.copyFileSync(toolsPath, toolsPath + '.bak');
if (patchedServer !== null) fs.copyFileSync(serverPath, serverPath + '.bak');
fs.writeFileSync(toolsPath, patchedTools, 'utf8');
if (patchedServer !== null) fs.writeFileSync(serverPath, patchedServer, 'utf8');

function nodeCheck(file) {
  const r = spawnSync(process.execPath, ['--check', file], { encoding: 'utf8' });
  return r.status === 0 ? null : (r.stderr || r.stdout || 'node --check failed');
}

const badTools = nodeCheck(toolsPath);
const badServer = patchedServer !== null ? nodeCheck(serverPath) : null;
if (badTools || badServer) {
  fs.copyFileSync(toolsPath + '.bak', toolsPath);
  if (patchedServer !== null) fs.copyFileSync(serverPath + '.bak', serverPath);
  console.log(JSON.stringify({
    changed: false,
    alreadyPatched: false,
    toolsCount: 0,
    detail: 'Patch failed syntax check, originals restored: ' + (badTools || badServer),
  }));
  process.exit(0);
}

const finalCount = (fs.readFileSync(toolsPath, 'utf8').match(/name:\s*'[a-z_]+'/g) || []).length;
console.log(JSON.stringify({
  changed: true,
  alreadyPatched: false,
  toolsCount: finalCount,
  detail: '15-tool patch applied: write_file, edit_file, delete_file, delete_directory, create_directory added' +
    (patchedServer !== null ? ' + AGENTS.md auto-load in server instructions' : ' (server instructions already patched)') +
    '. Backups saved as *.bak. Tools in src/tools.mjs: ' + finalCount + '.',
}));
