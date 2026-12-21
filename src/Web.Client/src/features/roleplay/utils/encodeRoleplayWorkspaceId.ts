/** roleplay 虚拟工作区 id 编码：前端独立镜像后端的 rp: 前缀口径，供发送链路构造桥参数。
 * 纯拼接语义，不校验、不裁剪 rpWs；后端据此路由到 roleplay 空间独立库。
 */
export const RP_SCOPE_PREFIX = 'rp:';

export function encodeRoleplayWorkspaceId(rpWs: string): string {
  return RP_SCOPE_PREFIX + rpWs;
}
