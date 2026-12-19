import type { InjectionKey } from 'vue';

import type { SchemaActionDescriptor, SchemaNode } from '../../../api/model/schema';
import type { SchemaButtonResolution } from '../../../utils/schema';

/** ConsolePanel 注入给递归 SnapshotNode 的共享面板状态与操作入口。 */
export interface SchemaPanelContext {
  values: Record<string, string>;
  evidence: Record<string, string>;
  commands: Record<string, string>;
  actions: Record<string, SchemaActionDescriptor>;
  grants: string[];
  builtin: boolean;
  editable: boolean;
  revision: number | null;
  busyActionId: string;
  digest: string;
  /** field/toggle/select 与命令参数的草稿值；key 为 schema field/参数名。 */
  draft: Record<string, string>;
  setDraft(field: string, value: string): void;
  buttonState(node: SchemaNode): SchemaButtonResolution;
  invokeButton(node: SchemaNode): void;
}

export const SCHEMA_PANEL_CONTEXT: InjectionKey<SchemaPanelContext> = Symbol('rolithax-schema-panel');
