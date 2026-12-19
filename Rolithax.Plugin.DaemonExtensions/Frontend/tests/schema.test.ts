import assert from 'node:assert/strict';
import { test } from 'node:test';

import {
  buildCommandArguments,
  buildMediaPath,
  bytesToBase64,
  collectEvidenceLabels,
  decodeBase64ToBytes,
  describeCheckStatus,
  extractCommandParams,
  filterCatalogEntries,
  formatBytes,
  formatProgressNumber,
  fullDisplayPath,
  getSchemaErrorInfo,
  isSafeRelativePath,
  joinRelativePath,
  normalizeCatalog,
  normalizeChecks,
  normalizeFileActionResponse,
  normalizePanel,
  normalizePreflight,
  normalizeSnapshot,
  parentRelativePath,
  parseProgressValue,
  prefillCommandArguments,
  prettySource,
  resolveButtonState,
  resolveDisplayValue,
  shortDigest,
  splitListLines,
  summarizeChecks,
  validateCommandValue,
  validateSafeRelativePath,
  validateSingleName,
} from '../src/utils/schema.ts';
import type { SchemaBoundInfo, SchemaNode } from '../src/api/model/schema.ts';

function node(partial: Partial<SchemaNode> & { id: string; kind: string }): SchemaNode {
  return { label: partial.id, children: [], ...partial } as SchemaNode;
}

function bound(partial: Partial<SchemaBoundInfo> = {}): SchemaBoundInfo {
  return {
    pluginId: 'demo.plugin',
    grants: [],
    commands: {},
    actions: {},
    ...partial,
  };
}

test('extractCommandParams 按模板顺序去重提取合法占位符', () => {
  assert.deepEqual(extractCommandParams('lp user {target} parent add {group}'), ['target', 'group']);
  assert.deepEqual(extractCommandParams('say {msg} again {msg}'), ['msg']);
  assert.deepEqual(extractCommandParams('list'), []);
  assert.deepEqual(extractCommandParams('bad {Upper} {1x} {} {ok-name}'), ['ok-name']);
  assert.deepEqual(extractCommandParams(null), []);
});

test('validateCommandValue 与原生规则一致：非空、≤128、不含空白', () => {
  assert.equal(validateCommandValue('Alex'), '');
  assert.equal(validateCommandValue(' alex '), '');
  assert.equal(validateCommandValue('group_1'), '');
  assert.notEqual(validateCommandValue(''), '');
  assert.notEqual(validateCommandValue('   '), '');
  assert.notEqual(validateCommandValue('a b'), '');
  assert.notEqual(validateCommandValue('a\tb'), '');
  assert.notEqual(validateCommandValue('x'.repeat(129)), '');
  assert.equal(validateCommandValue('x'.repeat(128)), '');
});

test('buildCommandArguments 优先草稿，回退日志值并 trim', () => {
  const template = 'lp user {target} parent add {group}';
  const built = buildCommandArguments(
    template,
    { target: 'Steve', group: 'vip' },
    { target: '  Alex  ' },
  );
  assert.deepEqual(built.params, ['target', 'group']);
  assert.deepEqual(built.arguments, { target: 'Alex', group: 'vip' });
  assert.deepEqual(built.errors, {});

  const invalid = buildCommandArguments(template, { target: 'Steve' }, { target: 'a b' });
  assert.ok(invalid.errors.target);
  assert.ok(invalid.errors.group);
  assert.equal(invalid.arguments.target, 'a b');
});

test('prefillCommandArguments 只回填模板声明的参数并 trim', () => {
  assert.deepEqual(
    prefillCommandArguments('cmd {a} {b}', { a: '  one ', b: 'two' }, { a: 'draft' }),
    { a: 'draft', b: 'two' },
  );
  assert.deepEqual(prefillCommandArguments('list', { a: 'x' }, {}), {});
});

test('resolveDisplayValue：值优先、evidence 显示“无”、否则“等待日志”', () => {
  const statusNode = node({ id: 'st', kind: 'status', field: 'state' });
  assert.deepEqual(resolveDisplayValue(statusNode, { state: '运行中' }, { state: 'line' }), {
    value: '运行中',
    display: '运行中',
  });
  assert.deepEqual(resolveDisplayValue(statusNode, { state: '   ' }, { state: 'line' }), {
    value: null,
    display: '无',
  });
  assert.deepEqual(resolveDisplayValue(statusNode, {}, {}), { value: null, display: '等待日志' });
  assert.deepEqual(resolveDisplayValue(node({ id: 'raw', kind: 'text' }), { state: 'x' }, {}), {
    value: null,
    display: '等待日志',
  });
});

test('列表、进度与 evidence 标签辅助函数', () => {
  assert.deepEqual(splitListLines('a\n\n b \r\nc'), ['a', 'b', 'c']);
  assert.deepEqual(splitListLines(null), []);
  assert.equal(parseProgressValue('42.5%'), 42.5);
  assert.equal(parseProgressValue(' 120 '), 100);
  assert.equal(parseProgressValue('-3'), 0);
  assert.equal(parseProgressValue('n/a'), null);
  assert.equal(parseProgressValue(''), null);
  assert.equal(formatProgressNumber(42.5), '42.5');
  assert.equal(formatProgressNumber(42), '42');

  const tree: SchemaNode[] = [
    node({
      id: 'sec',
      kind: 'section',
      children: [
        node({ id: 'status', kind: 'status', label: '状态', field: 'state' }),
        node({ id: 'input', kind: 'field', label: '输入', field: 'name' }),
        node({
          id: 'row',
          kind: 'row',
          children: [node({ id: 'text', kind: 'text', label: '摘要', field: 'summary' })],
        }),
      ],
    }),
  ];
  // 与原生客户端一致：field 输入控件不参与 evidence 标签覆盖，避免遮蔽同名状态字段。
  assert.deepEqual(collectEvidenceLabels(tree), { state: '状态', summary: '摘要' });
});

test('resolveButtonState：内置面板按命令处理，遵守 editable/revision/busy', () => {
  const btn = node({ id: 'btn', kind: 'button', label: '查询在线玩家', action: 'refresh-players' });
  const base = {
    bound: null,
    builtin: true,
    revision: 3,
    editable: true,
    busy: false,
    values: {},
    draft: {},
  };
  const builtinState = resolveButtonState(btn, base);
  assert.equal(builtinState.kind, 'command');
  assert.equal(builtinState.granted, true);
  assert.equal(builtinState.disabled, false);
  assert.equal(builtinState.template, '');

  assert.equal(resolveButtonState(btn, { ...base, editable: false }).disabled, true);
  assert.equal(resolveButtonState(btn, { ...base, revision: null }).disabled, true);
  assert.equal(resolveButtonState(btn, { ...base, busy: true }).disabled, true);
  assert.notEqual(resolveButtonState(btn, { ...base, busy: true }).reason, '');
});

test('resolveButtonState：bound 全量 map + grants 判授权，未授权/未知/参数错误禁用', () => {
  const b = bound({
    grants: ['add-parent'],
    commands: {
      'add-parent': 'lp user {target} parent add {group}',
      'refresh-players': 'list',
    },
    actions: {
      'read-config': { kind: 'file', operation: 'read', root: 'mcdr-config' },
      'server-status': { kind: 'host-task', taskId: 'server-status' },
    },
  });
  const input = {
    bound: b,
    builtin: false,
    revision: 7,
    editable: true,
    busy: false,
    values: { target: 'Steve' },
    draft: { group: 'vip' },
  };
  const cmd = resolveButtonState(
    node({ id: 'b1', kind: 'button', label: '加权限', action: 'add-parent' }),
    input,
  );
  assert.equal(cmd.kind, 'command');
  assert.equal(cmd.granted, true);
  assert.equal(cmd.disabled, false);
  assert.deepEqual(cmd.arguments, { target: 'Steve', group: 'vip' });
  assert.equal(cmd.template, 'lp user {target} parent add {group}');

  // 未授权命令
  const ungranted = resolveButtonState(
    node({ id: 'b2', kind: 'button', label: '刷新', action: 'refresh-players' }),
    input,
  );
  assert.equal(ungranted.kind, 'command');
  assert.equal(ungranted.granted, false);
  assert.equal(ungranted.disabled, true);
  assert.match(ungranted.reason, /未授权/);

  // 未授权动作（actions 为全量声明）
  const fileAction = resolveButtonState(
    node({ id: 'b3', kind: 'button', label: '读取配置', action: 'read-config' }),
    input,
  );
  assert.equal(fileAction.kind, 'action');
  assert.equal(fileAction.granted, false);
  assert.equal(fileAction.disabled, true);
  assert.equal(fileAction.descriptor?.kind, 'file');

  // 已授权动作
  const grantedAction = resolveButtonState(
    node({ id: 'b4', kind: 'button', label: '读取配置', action: 'read-config' }),
    { ...input, bound: { ...b, grants: ['add-parent', 'read-config'] } },
  );
  assert.equal(grantedAction.kind, 'action');
  assert.equal(grantedAction.disabled, false);
  assert.equal(grantedAction.descriptor?.operation, 'read');

  // 参数错误导致禁用
  const invalid = resolveButtonState(
    node({ id: 'b5', kind: 'button', label: '加权限', action: 'add-parent' }),
    { ...input, draft: { group: 'a b' } },
  );
  assert.equal(invalid.disabled, true);
  assert.match(invalid.reason, /group/);

  // 草稿为空字符串时覆盖日志值，仍视为未填写
  const cleared = resolveButtonState(
    node({ id: 'b6', kind: 'button', label: '加权限', action: 'add-parent' }),
    { ...input, draft: { group: '' } },
  );
  assert.equal(cleared.disabled, true);

  // 未知 action
  const unknown = resolveButtonState(
    node({ id: 'b7', kind: 'button', label: '未知', action: 'missing' }),
    input,
  );
  assert.equal(unknown.kind, 'unknown');
  assert.equal(unknown.disabled, true);
  assert.match(unknown.reason, /未知操作/);

  // revision 缺失 / 执行中 / 不可交互
  assert.equal(resolveButtonState(node({ id: 'b8', kind: 'button', action: 'add-parent' }), { ...input, revision: null }).disabled, true);
  assert.equal(resolveButtonState(node({ id: 'b9', kind: 'button', action: 'add-parent' }), { ...input, busy: true }).disabled, true);
  assert.equal(resolveButtonState(node({ id: 'b10', kind: 'button', action: 'add-parent' }), { ...input, editable: false }).disabled, true);
});

test('文件相对路径校验与拼接', () => {
  assert.equal(isSafeRelativePath('', { allowEmpty: true }), true);
  assert.equal(isSafeRelativePath(''), false);
  assert.equal(isSafeRelativePath('plugins/foo.yml'), true);
  assert.equal(isSafeRelativePath('目录/文件.txt'), true);
  assert.equal(isSafeRelativePath('.hidden'), true);
  assert.equal(isSafeRelativePath('/etc/passwd'), false);
  assert.equal(isSafeRelativePath('a\\b'), false);
  assert.equal(isSafeRelativePath('C:/x'), false);
  assert.equal(isSafeRelativePath('a/../b'), false);
  assert.equal(isSafeRelativePath('a/./b'), false);
  assert.equal(isSafeRelativePath('a//b'), false);
  assert.equal(isSafeRelativePath('a/b/'), false);
  assert.equal(isSafeRelativePath('a/CON'), false);
  assert.equal(isSafeRelativePath('a/con.txt'), false);
  assert.equal(isSafeRelativePath('a/b\u0000c'), false);

  assert.notEqual(validateSafeRelativePath('/abs'), '');
  assert.notEqual(validateSafeRelativePath('a/../b'), '');
  assert.equal(validateSafeRelativePath('', { allowEmpty: true }), '');
  assert.equal(validateSafeRelativePath('a/b'), '');
  assert.equal(validateSingleName('config.yml'), '');
  assert.notEqual(validateSingleName('a/b'), '');
  assert.notEqual(validateSingleName('..'), '');
  assert.notEqual(validateSingleName(''), '');

  assert.equal(joinRelativePath('plugins', 'foo.yml'), 'plugins/foo.yml');
  assert.equal(joinRelativePath('', 'foo.yml'), 'foo.yml');
  assert.equal(joinRelativePath('plugins/', '/foo.yml'), 'plugins/foo.yml');
  assert.equal(parentRelativePath('plugins/sub/foo.yml'), 'plugins/sub');
  assert.equal(parentRelativePath('foo.yml'), '');
  assert.equal(parentRelativePath(''), '');
  assert.equal(fullDisplayPath('mcdr-config', 'config.yml'), 'mcdr-config/config.yml');
  assert.equal(fullDisplayPath('mcdr-config', ''), 'mcdr-config/');
});

test('base64 编解码往返与 data URL 前缀兼容', () => {
  const bytes = new Uint8Array([0, 1, 2, 65, 66, 67, 255, 254]);
  const encoded = bytesToBase64(bytes);
  assert.deepEqual(Array.from(decodeBase64ToBytes(encoded)), Array.from(bytes));
  assert.deepEqual(Array.from(decodeBase64ToBytes(`data:application/octet-stream;base64,${encoded}`)), Array.from(bytes));
  assert.deepEqual(Array.from(decodeBase64ToBytes('')), []);
});

test('错误信息提取兼容 SchemaApiError 形态、普通 Error 与字符串', () => {
  const conflict = getSchemaErrorInfo({ name: 'SchemaApiError', message: '授权已变化', status: 409 });
  assert.deepEqual(conflict, { message: '授权已变化', status: 409, conflict: true });
  assert.equal(getSchemaErrorInfo(new Error('boom')).message, 'boom');
  assert.equal(getSchemaErrorInfo('network').message, 'network');
  assert.equal(getSchemaErrorInfo(null, '兜底').message, '兜底');
  const wrapped = getSchemaErrorInfo({ message: 'Request failed', response: { status: 403, data: { message: '没有权限' } } });
  assert.equal(wrapped.message, 'Request failed');
  assert.equal(wrapped.status, 403);
});

test('normalizeSnapshot / normalizePanel 容忍缺省与异常字段', () => {
  assert.equal(normalizeSnapshot(null), null);
  assert.equal(normalizeSnapshot({ values: {} }), null);
  const snapshot = normalizeSnapshot({
    revision: '2',
    packageRevision: 5,
    pluginId: 'demo.plugin',
    title: 'Demo',
    stale: 1,
    nodes: [
      {
        id: 'sec',
        kind: 'section',
        label: '概览',
        children: [
          { id: 'metric', kind: 'metric', label: '人数', field: 'online', unit: '人', tone: 'primary' },
          { kind: 'text', label: '无 id 节点' },
          { bad: true },
        ],
      },
      { id: 'img', kind: 'image', label: '图', asset: 'banner' },
    ],
    values: { online: 12, flag: true, bad: { x: 1 } },
    evidence: { online: 'There are 12 of a max of 20 players online', count: 3 },
  });
  assert.ok(snapshot);
  assert.equal(snapshot!.revision, 2);
  assert.equal(snapshot!.packageRevision, 5);
  assert.equal(snapshot!.stale, false);
  assert.equal(snapshot!.nodes.length, 2);
  assert.equal(snapshot!.nodes[0].children!.length, 2);
  assert.equal(snapshot!.nodes[0].children![1].id, 'text-1');
  assert.deepEqual(snapshot!.values, { online: '12', flag: 'true' });
  assert.deepEqual(snapshot!.evidence, { online: 'There are 12 of a max of 20 players online', count: '3' });

  const panel = normalizePanel({
    bound: {
      pluginId: 'demo.plugin',
      name: 'Demo',
      version: '1.0.0',
      digest: 'abc',
      grants: ['refresh-players'],
      commands: { 'refresh-players': 'list', weird: { text: 'say hi' }, bad: 3 },
      actions: { inspect: { kind: 'file', operation: 'read', root: 'mcdr-config' }, broken: 'x' },
    },
    builtin: false,
    snapshot,
    preflight: [{ kind: 'mod', id: 'LuckPerms', version: '5.4.x', status: 'unknown', detected: null, label: 'LuckPerms 版本未知' }, 'bad'],
    compatibility: '  ',
    runtime: { available: true, engineVersion: '0.1.0', maxLogBatch: 128 },
  });
  assert.equal(panel.bound?.pluginId, 'demo.plugin');
  assert.deepEqual(panel.bound?.grants, ['refresh-players']);
  assert.deepEqual(panel.bound?.commands, { 'refresh-players': 'list', weird: 'say hi' });
  assert.deepEqual(Object.keys(panel.bound?.actions || {}), ['inspect']);
  assert.equal(panel.compatibility, null);
  assert.equal(panel.preflight.length, 1);
  assert.equal(panel.preflight[0].status, 'unknown');
  assert.equal(panel.runtime?.available, true);
  assert.equal(normalizePanel({ bound: { name: 'x' } }).bound, null);
  assert.equal(normalizePanel(null).builtin, false);
});

test('normalizePreflight / normalizeCatalog / normalizeChecks', () => {
  const preflight = normalizePreflight({
    plugin: { id: 'demo.plugin', name: 'Demo', version: '1.1.0', digest: 'd' },
    commands: { refresh: 'list' },
    actions: { 'list-config': { kind: 'file', operation: 'list', root: 'mcdr-config', path: '' } },
    checks: [{ kind: 'minecraftPlugin', id: 'LuckPerms', version: '5.4.x', status: 'compatible', detected: '5.4.10', label: 'LP' }],
  });
  assert.equal(preflight.plugin.id, 'demo.plugin');
  assert.equal(preflight.commands.refresh, 'list');
  assert.equal(preflight.actions['list-config'].operation, 'list');
  assert.equal(preflight.checks[0].detected, '5.4.10');
  assert.equal(normalizePreflight({}).plugin.id, '');

  const catalog = normalizeCatalog({
    source: 'https://example.com/repo',
    revision: 'abcdef1234567',
    name: 'Demo Repo',
    description: 'desc',
    entries: [
      { id: 'a.plugin', name: 'A', version: '1.0.0', installed: true, installedDigest: 'x', authors: ['me'], iconAssetId: 'i' },
      { id: 'b.plugin', name: 'B', version: '2.0.0' },
      { name: 'missing id' },
    ],
  });
  assert.equal(catalog.entries.length, 2);
  assert.equal(catalog.entries[0].installed, true);
  assert.deepEqual(catalog.entries[0].authors, ['me']);
  assert.equal(catalog.entries[1].installed, false);

  assert.deepEqual(normalizeChecks(null), []);
  assert.equal(normalizeChecks([{ kind: 'mod', id: 'x', status: 'incompatible' }])[0].status, 'incompatible');
});

test('normalizeFileActionResponse 解析 entries / 字符串结果 / snapshot', () => {
  const list = normalizeFileActionResponse({
    snapshot: { revision: 1, packageRevision: 2, pluginId: 'p', title: 't', stale: false, nodes: [], values: {}, evidence: {} },
    result: { entries: [{ name: 'b.txt', isDirectory: false }, { name: 'dir', isDirectory: true }, { bad: 1 }] },
  });
  assert.equal(list.result?.entries?.length, 2);
  assert.equal(list.result?.entries?.[1].isDirectory, true);
  assert.equal(list.snapshot?.packageRevision, 2);
  const read = normalizeFileActionResponse({ result: { content: 'hello' } });
  assert.equal(read.result?.content, 'hello');
  const stringResult = normalizeFileActionResponse({ result: 'raw' });
  assert.equal(stringResult.result?.content, 'raw');
  assert.deepEqual(normalizeFileActionResponse(null).result, null);
});

test('目录与展示辅助：过滤、来源、摘要、字节、检查状态', () => {
  const entries = normalizeCatalog({
    entries: [
      { id: 'rolithax.paper-overview', name: 'Paper 概览', description: '在线玩家与 TPS', version: '1.1.0', authors: ['WLudy'] },
      { id: 'rolithax.chunky', name: 'Chunky', description: '预生成区块', version: '1.0.0' },
    ],
  }).entries;
  assert.equal(filterCatalogEntries(entries, '').length, 2);
  assert.equal(filterCatalogEntries(entries, 'TPS').length, 1);
  assert.equal(filterCatalogEntries(entries, 'paper 在线').length, 1);
  assert.equal(filterCatalogEntries(entries, 'chunky 在线').length, 0);
  assert.equal(filterCatalogEntries(entries, 'wludy').length, 1);

  assert.equal(prettySource('https://github.com/WLudy1012/rolithax-schema-plugins.git'), 'github.com/WLudy1012/rolithax-schema-plugins');
  assert.equal(prettySource(''), '未知来源');
  assert.equal(shortDigest('abcdef1234567890'), 'abcdef123456…');
  assert.equal(shortDigest(''), '—');
  assert.equal(formatBytes(0), '0 B');
  assert.equal(formatBytes(1024), '1.0 KiB');
  assert.equal(formatBytes(128 * 1024 * 1024), '128.00 MiB');
  assert.equal(buildMediaPath('digest', 'banner'), '/api/plugin/mslx-plugin-rolithax/schema/web/media/digest/banner');
  assert.equal(buildMediaPath('', 'banner'), '');

  const summary = summarizeChecks([
    { kind: 'mod', id: 'a', status: 'compatible' },
    { kind: 'mod', id: 'b', status: 'unknown' },
    { kind: 'mod', id: 'c', status: 'incompatible' },
    { kind: 'mod', id: 'd', status: 'weird' },
  ]);
  assert.deepEqual(summary, { compatible: 1, incompatible: 1, unknown: 2, total: 4 });
  assert.equal(describeCheckStatus('compatible').label, '兼容');
  assert.equal(describeCheckStatus('incompatible').label, '不兼容');
  assert.equal(describeCheckStatus('unknown').label, '无法确认');
});
