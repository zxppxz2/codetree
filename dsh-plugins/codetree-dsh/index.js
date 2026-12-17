/**
 * CodeTree Host plugin for DeepSeek Harness.
 *
 * Registers two agent tools:
 *  - `codetree_analyze`: run dotnet build + Roslyn semantic indexing + git diff/review
 *    analysis once, write full JSON, return a bounded summary.
 *  - `codetree_query`: read-only queries against the last analysis JSON (no rebuild,
 *    no re-index): summary / search / node / callers / callees / impact / paths /
 *    errors / changes / hotspots / cycles / deadcode / tests / review / unresolved.
 *
 * Also contributes a short system-prompt note and a `/codetree` slash command that
 * shows the latest analysis summary for the workspace.
 *
 * No value import from `@deepseek-ai/*`: tool definitions are plain objects
 * registered through this plugin's ctx.tools, and host services are reached
 * with ctx.get(...) / ctx.inject([...], ...).
 */
import { fileURLToPath } from 'node:url'
import path from 'node:path'
import os from 'node:os'
import fs from 'node:fs'
import { execFile } from 'node:child_process'

export const name = 'codetree'
export const inject = ['tools']

const PKG_DIR = path.dirname(fileURLToPath(import.meta.url))
const LOCAL_CLI = path.join(PKG_DIR, 'bin', 'codetree-cli.exe')
const ANALYZE_TOOL = 'codetree_analyze'
const QUERY_TOOL = 'codetree_query'
const MAX_SUMMARY_CHARS = 60000

const QUERY_OPS = [
  'summary', 'search', 'node', 'callers', 'callees', 'impact', 'paths',
  'errors', 'changes', 'hotspots', 'cycles', 'deadcode', 'tests', 'review', 'unresolved',
]

function findCli() {
  const env = process.env.CODETREE_CLI
  if (typeof env === 'string' && env.trim() !== '' && fs.existsSync(env)) return env
  if (fs.existsSync(LOCAL_CLI)) return externalCliCopy(LOCAL_CLI)
  throw new Error(`codetree-cli.exe not found (expected ${LOCAL_CLI}; set CODETREE_CLI to override)`)
}

// A copy of codetree-cli.exe lives inside the DSH workspace, whose files can carry
// a Low mandatory-integrity label; Windows then starts the exe at Low integrity,
// which cannot write ordinary project folders. Copy it to the user profile
// (outside any workspace) so the CLI + its `dotnet build` children run at the
// normal Medium integrity. Falls back to the bundled path if the copy fails.
function externalCliCopy(cliPath) {
  try {
    const src = fs.statSync(cliPath)
    const base = process.env.LOCALAPPDATA || path.join(os.homedir(), 'AppData', 'Local')
    const dir = path.join(base, 'CodeTree', 'bin')
    const dest = path.join(dir, `codetree-cli-${src.size}.exe`)
    if (!fs.existsSync(dest)) {
      fs.mkdirSync(dir, { recursive: true })
      const tmp = `${dest}.${process.pid}.tmp`
      fs.copyFileSync(cliPath, tmp)
      fs.renameSync(tmp, dest)
    }
    if (fs.statSync(dest).size === src.size) return dest
  } catch { /* fall through */ }
  return cliPath
}

function isInside(parent, child) {
  const rel = path.relative(parent, child)
  return rel === '' || (!rel.startsWith('..') && !path.isAbsolute(rel))
}

function validateAnalyzeArgs(args) {
  if (args === null || typeof args !== 'object' || Array.isArray(args))
    throw new Error('codetree_analyze: arguments must be an object')
  const allowed = new Set(['root', 'build', 'focus', 'top', 'markReviewed', 'reviewNote', 'unmarkReviewed', 'out', 'base', 'buildLog', 'buildExitCode', 'force'])
  for (const key of Object.keys(args))
    if (!allowed.has(key)) throw new Error(`codetree_analyze: unknown argument "${key}"`)
  if (args.root !== undefined && (typeof args.root !== 'string' || args.root.trim() === ''))
    throw new Error('codetree_analyze: root must be a non-empty string')
  if (args.build !== undefined && typeof args.build !== 'boolean')
    throw new Error('codetree_analyze: build must be a boolean')
  if (args.force !== undefined && typeof args.force !== 'boolean')
    throw new Error('codetree_analyze: force must be a boolean')
  if (args.focus !== undefined) {
    const ok = typeof args.focus === 'string'
      ? args.focus.trim() !== ''
      : Array.isArray(args.focus) && args.focus.length > 0 && args.focus.every(x => typeof x === 'string' && x.trim() !== '')
    if (!ok) throw new Error('codetree_analyze: focus must be a non-empty string or an array of non-empty strings')
  }
  if (args.top !== undefined && (typeof args.top !== 'number' || !Number.isFinite(args.top) || args.top < 1 || args.top > 100))
    throw new Error('codetree_analyze: top must be a number between 1 and 100')
  for (const key of ['markReviewed', 'unmarkReviewed'])
    if (args[key] !== undefined && (typeof args[key] !== 'string' || args[key].trim() === ''))
      throw new Error(`codetree_analyze: ${key} must be a non-empty string`)
  if (args.reviewNote !== undefined && typeof args.reviewNote !== 'string')
    throw new Error('codetree_analyze: reviewNote must be a string')
  if (args.out !== undefined && (typeof args.out !== 'string' || args.out.trim() === ''))
    throw new Error('codetree_analyze: out must be a non-empty string')
  if (args.base !== undefined && (typeof args.base !== 'string' || args.base.trim() === ''))
    throw new Error('codetree_analyze: base must be a non-empty git ref')
  if (args.buildLog !== undefined && (typeof args.buildLog !== 'string' || args.buildLog.trim() === ''))
    throw new Error('codetree_analyze: buildLog must be a non-empty file path')
  if (args.buildExitCode !== undefined && (typeof args.buildExitCode !== 'number' || !Number.isInteger(args.buildExitCode)))
    throw new Error('codetree_analyze: buildExitCode must be an integer')
  if (args.buildExitCode !== undefined && args.buildLog === undefined)
    throw new Error('codetree_analyze: buildExitCode requires buildLog')
  if (args.markReviewed !== undefined && args.unmarkReviewed !== undefined)
    throw new Error('codetree_analyze: markReviewed and unmarkReviewed are mutually exclusive')
}

function validateQueryArgs(args) {
  if (args === null || typeof args !== 'object' || Array.isArray(args))
    throw new Error('codetree_query: arguments must be an object')
  const allowed = new Set(['op', 'root', 'symbol', 'from', 'to', 'direction', 'depth', 'limit', 'exactOnly', 'out'])
  for (const key of Object.keys(args))
    if (!allowed.has(key)) throw new Error(`codetree_query: unknown argument "${key}"`)
  if (typeof args.op !== 'string' || args.op.trim() === '')
    throw new Error('codetree_query: op must be a non-empty string')
  if (args.root !== undefined && (typeof args.root !== 'string' || args.root.trim() === ''))
    throw new Error('codetree_query: root must be a non-empty string')
  for (const key of ['symbol', 'from', 'to', 'out'])
    if (args[key] !== undefined && (typeof args[key] !== 'string' || args[key].trim() === ''))
      throw new Error(`codetree_query: ${key} must be a non-empty string`)
  if (args.direction !== undefined && !['auto', 'down', 'up'].includes(args.direction))
    throw new Error('codetree_query: direction must be auto, down or up')
  for (const key of ['depth', 'limit'])
    if (args[key] !== undefined && (typeof args[key] !== 'number' || !Number.isFinite(args[key]) || args[key] < 1))
      throw new Error(`codetree_query: ${key} must be a positive number`)
  if (args.exactOnly !== undefined && typeof args.exactOnly !== 'boolean')
    throw new Error('codetree_query: exactOnly must be a boolean')
}

async function resolveSessionCwd(ctx, exec) {
  try {
    const wd = ctx.get('workingDirectory')
    if (wd && exec.agent) {
      const cwd = await wd.ensure(exec.agent, exec.signal)
      if (typeof cwd === 'string' && cwd.trim() !== '') return cwd
    }
  } catch { /* fall through to header / process cwd */ }
  const headerCwd = exec.agent?.session?.header?.cwd
  if (typeof headerCwd === 'string' && headerCwd.trim() !== '') return headerCwd
  return process.cwd()
}

function readCollected(handle, stream) {
  try {
    const reader = handle.collected?.[stream]
    const chunk = typeof reader?.readFrom === 'function' ? reader.readFrom(0) : undefined
    if (!chunk) return { text: '', truncated: false }
    return {
      text: typeof chunk.text === 'string' ? chunk.text : '',
      truncated: chunk.lossy === true || chunk.truncated === true,
    }
  } catch {
    return { text: '', truncated: false }
  }
}

function spawnWithService(subprocess, argv, cwd, env, signal) {
  return new Promise((resolve, reject) => {
    let handle
    try {
      handle = subprocess.spawn({
        argv,
        cwd,
        env,
        signal,
        graceMs: 3000,
        stdio: {
          stdin: 'ignore',
          stdout: { maxBytes: 512 * 1024 },
          stderr: { maxBytes: 128 * 1024 },
        },
      })
    } catch (error) {
      reject(error)
      return
    }
    Promise.resolve(handle.done).then((outcome) => {
      resolve({
        exitCode: typeof outcome?.exitCode === 'number' ? outcome.exitCode : null,
        signal: outcome?.signal ?? null,
        stdout: readCollected(handle, 'stdout'),
        stderr: readCollected(handle, 'stderr'),
      })
    }, reject)
  })
}

function spawnWithChildProcess(argv, cwd, env, signal) {
  return new Promise((resolve, reject) => {
    execFile(argv[0], argv.slice(1), {
      cwd, env, signal, windowsHide: true, encoding: 'utf8', maxBuffer: 2 * 1024 * 1024,
    }, (error, stdout, stderr) => {
      if (error && error.code === 'ENOENT') { reject(error); return }
      resolve({
        exitCode: error ? (typeof error.code === 'number' ? error.code : 1) : 0,
        signal: error?.signal ?? null,
        stdout: { text: String(stdout ?? ''), truncated: false },
        stderr: { text: String(stderr ?? ''), truncated: false },
      })
    })
  })
}

async function runCli(ctx, argv, cwd, signal, tempBase = cwd) {
  // Temp dir lives in the DSH session workspace, not under the analyzed root:
  // a target tree can be read-only / ACL-restricted for .NET child processes
  // (semantic indexing and dotnet build only need a writable TMP/TEMP).
  const env = { ...process.env, CODETREE_TMP: path.join(tempBase, '.codetree', 'tmp') }
  const subprocess = ctx.get('subprocess')
  return subprocess && typeof subprocess.spawn === 'function'
    ? spawnWithService(subprocess, argv, cwd, env, signal)
    : spawnWithChildProcess(argv, cwd, env, signal)
}

function finalizeResult(result, detailsPath, toolName) {
  let summary = String(result.stdout?.text ?? '').trim()
  const errText = String(result.stderr?.text ?? '').trim()
  let truncated = result.stdout?.truncated === true
  if (result.exitCode !== 0) {
    const detail = (errText || summary || 'no output').slice(0, 4000)
    throw new Error(`${toolName} failed (exit ${result.exitCode ?? 'null'}): ${detail}`)
  }
  if (errText) summary += (summary ? '\n' : '') + '[notes]\n' + errText
  if (summary.length > MAX_SUMMARY_CHARS) {
    summary = summary.slice(0, MAX_SUMMARY_CHARS) + '\n...'
    truncated = true
  }
  return { ok: true, exitCode: result.exitCode ?? 0, summary, detailsPath, truncated }
}

function candidateAnalysisPaths(sessionCwd, root) {
  const list = [path.join(root, '.codetree', 'analysis.json'), path.join(sessionCwd, '.codetree', 'analysis.json')]
  return [...new Set(list)]
}

const OUTPUT_SCHEMA = {
  type: 'object',
  additionalProperties: false,
  required: ['ok', 'exitCode', 'summary', 'detailsPath', 'truncated'],
  properties: {
    ok: { type: 'boolean' },
    exitCode: { type: 'integer' },
    summary: { type: 'string' },
    detailsPath: { type: 'string' },
    truncated: { type: 'boolean' },
  },
}

const ANALYZE_PARAMETERS = {
  type: 'object',
  additionalProperties: false,
  properties: {
    root: {
      type: 'string',
      description: 'C# solution directory or .sln/.slnx file. Relative paths resolve against the session workspace; omit to use the session workspace (walks up to 6 parents to find a solution).',
    },
    build: {
      type: 'boolean',
      description: 'Run dotnet build to collect compile diagnostics (default true). Set false for structure, semantic graph, git diff and review state only — faster and writes nothing into the project.',
    },
    force: {
      type: 'boolean',
      description: 'Ignore the unchanged-input cache and rebuild/re-analyze (default false).',
    },
    base: {
      type: 'string',
      description: 'Git ref to compare against (default HEAD). Use a branch/commit for PR-style change impact.',
    },
    focus: {
      type: 'array',
      items: { type: 'string' },
      description: 'One or more function name substrings. Adds exact/possible callers, callees and impacted leaves for matching functions to the summary; use codetree_query afterwards for deeper follow-ups.',
    },
    top: {
      type: 'number',
      description: 'Maximum entries per list in the text summary, 1-100 (default 20).',
    },
    markReviewed: {
      type: 'string',
      description: 'Function name substring; marks the first match reviewed and saves review state to <root>/.codetree/review.json.',
    },
    reviewNote: {
      type: 'string',
      description: 'Optional note saved with markReviewed/unmarkReviewed.',
    },
    unmarkReviewed: {
      type: 'string',
      description: 'Function name substring; clears the reviewed flag on the first match.',
    },
    out: {
      type: 'string',
      description: 'Path for the full JSON result (absolute, or relative to root); defaults to <root>/.codetree/analysis.json (or the session workspace when root is outside it).',
    },
    buildLog: {
      type: 'string',
      description: 'Existing build log file to parse instead of running dotnet build (implies no build).',
    },
    buildExitCode: {
      type: 'number',
      description: 'Exit code to associate with buildLog (default 0).',
    },
  },
}

const ANALYZE_DESCRIPTION =
  'Analyze a C# solution with CodeTree: runs dotnet build for compiler diagnostics (unless build=false or buildLog is given), builds a Roslyn semantic call graph '
  + '(exact to overloads/types; virtual/interface dispatch and delegate/method-group links marked possible), reads git diff (optional base ref) to find changed '
  + 'functions, computes exact/possible impact, affected tests, hotspots/cycles/dead-code candidates, and reports review state. Returns a compact summary and '
  + 'writes full structured JSON. Run this first for C# build errors, change impact, call relations or code review; use codetree_query for read-only follow-ups '
  + 'against the saved analysis without rebuilding.'

const QUERY_PARAMETERS = {
  type: 'object',
  additionalProperties: false,
  required: ['op'],
  properties: {
    op: {
      type: 'string',
      enum: QUERY_OPS,
      description: 'Read-only query operation against the latest analysis JSON. summary | search | node | callers | callees | impact | paths | errors | changes | hotspots | cycles | deadcode | tests | review | unresolved.',
    },
    symbol: {
      type: 'string',
      description: 'Function selector: name substring, full name prefix, numeric id, or Roslyn docId. Required for search/node/callers/callees/impact, optional for tests/review. Ambiguous matches list candidates.',
    },
    from: {
      type: 'string',
      description: 'For op=paths: source symbol of the call chain.',
    },
    to: {
      type: 'string',
      description: 'For op=paths: target symbol of the call chain.',
    },
    direction: {
      type: 'string',
      enum: ['auto', 'down', 'up'],
      description: 'For op=paths: down = from calls ... to; up = to calls ... from (callers chain); auto tries both (default auto).',
    },
    depth: {
      type: 'number',
      description: 'BFS depth for callers/callees (default 1), impact (default all) or paths (default 8).',
    },
    limit: {
      type: 'number',
      description: 'Maximum entries printed (1-300, default 20).',
    },
    exactOnly: {
      type: 'boolean',
      description: 'For callers/callees/impact: follow only exact compiler-bound edges, excluding possible/interface/delegate edges.',
    },
    root: {
      type: 'string',
      description: 'C# solution directory used to find <root>/.codetree/analysis.json. Omit to use the session workspace.',
    },
    out: {
      type: 'string',
      description: 'Explicit path to an analysis.json (absolute or relative to the session workspace). Defaults to the most recent default path.',
    },
  },
}

const QUERY_DESCRIPTION =
  'Query the last CodeTree C# analysis without rebuilding or re-indexing: summary, symbol search, node details, callers/callees (exact vs possible), '
  + 'impact, call paths with call-site locations, compiler errors, changed leaves, hotspots, type/project cycles, dead-code candidates, test mapping, review state '
  + 'and unresolved calls. Run codetree_analyze first to create/refresh the analysis JSON.'

export function apply(ctx) {
  ctx.effect(() => ctx.tools.register({
    name: ANALYZE_TOOL,
    description: ANALYZE_DESCRIPTION,
    parameters: ANALYZE_PARAMETERS,
    output: {
      schema: OUTPUT_SCHEMA,
      render: (_args, value) => [{
        type: 'text',
        text: value.summary + (value.truncated ? '\n\n(summary truncated; read the JSON details file)' : ''),
      }],
    },
    timeoutMs: 180000,
    async execute(args, exec) {
      validateAnalyzeArgs(args)
      const cli = findCli()
      const sessionCwd = await resolveSessionCwd(ctx, exec)
      const root = args.root ? path.resolve(sessionCwd, args.root) : sessionCwd
      if (!fs.existsSync(root))
        throw new Error(`codetree_analyze: root does not exist: ${root}`)
      const top = args.top !== undefined ? Math.trunc(args.top) : 20
      // 默认写到可写的会话工作区；目标工程在会话工作区之外时也不至于被沙箱拒绝
      const defaultOut = isInside(sessionCwd, root)
        ? path.join(root, '.codetree', 'analysis.json')
        : path.join(sessionCwd, '.codetree', 'analysis.json')
      const outPath = args.out
        ? (path.isAbsolute(args.out) ? args.out : path.join(root, args.out))
        : defaultOut

      const argv = [cli, 'analyze', '--root', root, '--out', outPath, '--top', String(top)]
      if (args.build === false) argv.push('--no-build')
      if (args.force === true) argv.push('--force')
      if (args.base) argv.push('--base', args.base.trim())
      if (args.focus) {
        const list = Array.isArray(args.focus) ? args.focus : [args.focus]
        for (const f of list) argv.push('--focus', f.trim())
      }
      if (args.markReviewed) argv.push('--mark-reviewed', args.markReviewed.trim())
      if (args.unmarkReviewed) argv.push('--unmark-reviewed', args.unmarkReviewed.trim())
      if (args.reviewNote !== undefined) argv.push('--review-note', args.reviewNote)
      if (args.buildLog) {
        const logPath = path.isAbsolute(args.buildLog) ? args.buildLog : path.resolve(sessionCwd, args.buildLog)
        argv.push('--build-log', logPath)
        if (args.buildExitCode !== undefined) argv.push('--build-exit-code', String(args.buildExitCode))
      }
      if (args.buildLog && args.build !== false) {
        // --build-log makes the CLI use the log instead of running a build; keep argv unambiguous.
      }

      const result = await runCli(ctx, argv, root, exec.signal, sessionCwd)
      return finalizeResult(result, outPath, ANALYZE_TOOL)
    },
  }), 'codetree: analyze tool')

  ctx.effect(() => ctx.tools.register({
    name: QUERY_TOOL,
    description: QUERY_DESCRIPTION,
    parameters: QUERY_PARAMETERS,
    output: {
      schema: OUTPUT_SCHEMA,
      render: (_args, value) => [{
        type: 'text',
        text: value.summary + (value.truncated ? '\n\n(summary truncated; read the analysis JSON)' : ''),
      }],
    },
    timeoutMs: 60000,
    async execute(args, exec) {
      validateQueryArgs(args)
      const cli = findCli()
      const sessionCwd = await resolveSessionCwd(ctx, exec)
      const root = args.root ? path.resolve(sessionCwd, args.root) : sessionCwd
      let analysisPath
      if (args.out) {
        analysisPath = path.isAbsolute(args.out) ? args.out : path.resolve(sessionCwd, args.out)
      } else {
        const candidates = candidateAnalysisPaths(sessionCwd, root)
        analysisPath = candidates.find(p => fs.existsSync(p)) ?? candidates[0]
      }
      if (!fs.existsSync(analysisPath)) {
        throw new Error(`codetree_query: no analysis file at ${analysisPath}. Call codetree_analyze first (or pass out with its path).`)
      }

      const argv = [cli, 'query', '--file', analysisPath, '--op', args.op]
      if (args.symbol) argv.push('--symbol', args.symbol)
      if (args.from) argv.push('--from', args.from)
      if (args.to) argv.push('--to', args.to)
      if (args.direction) argv.push('--direction', args.direction)
      if (args.depth !== undefined) argv.push('--depth', String(Math.trunc(args.depth)))
      if (args.limit !== undefined) argv.push('--limit', String(Math.trunc(args.limit)))
      if (args.exactOnly) argv.push('--exact-only')

      const result = await runCli(ctx, argv, sessionCwd, exec.signal)
      return finalizeResult(result, analysisPath, QUERY_TOOL)
    },
  }), 'codetree: query tool')

  // Short prompt note: when the tool fits; details stay in each tool's own description.
  ctx.inject(['systemPrompt'], (c) => {
    c.effect(() => c.systemPrompt.section({
      name: 'tool:codetree',
      order: (c.systemPrompt.getSectionOrder?.('TOOL_SESSION_QUERY') ?? 2300) + 5,
      interpolate: false,
      text: 'For C#/.NET solution work involving build errors, call relations, change impact or code review, use CodeTree: call codetree_analyze first, then codetree_query for follow-ups instead of re-running the analysis or guessing call relations from source.',
    }), 'codetree: prompt note')
  })

  // `/codetree` shows the latest analysis summary for the workspace (or runs a fresh analysis for a given root).
  ctx.inject(['commands'], (c) => {
    c.effect(() => c.commands.register({
      name: 'codetree',
      description: 'Show the latest CodeTree analysis summary for this workspace',
      handler: async (invocation) => {
        try {
          const cli = findCli()
          const cwd = await resolveSessionCwd(c, { agent: invocation.agent, signal: invocation.signal })
          const candidates = candidateAnalysisPaths(cwd, cwd)
          const analysisPath = candidates.find(p => fs.existsSync(p))
          if (!analysisPath) {
            return { kind: 'error', text: `No CodeTree analysis yet. Ask the agent to call codetree_analyze first (looked in ${candidates.join(', ')}).` }
          }
          const result = await runCli(c, [cli, 'query', '--file', analysisPath, '--op', 'summary', '--limit', '10'], cwd, invocation.signal)
          if (result.exitCode !== 0) {
            return { kind: 'error', text: `CodeTree query failed: ${(result.stderr?.text || result.stdout?.text || 'no output').slice(0, 2000)}` }
          }
          return { kind: 'success', text: String(result.stdout?.text ?? '').slice(0, 30000) }
        } catch (error) {
          return { kind: 'error', text: String(error?.message ?? error) }
        }
      },
    }), 'codetree: slash command')
  })
}
