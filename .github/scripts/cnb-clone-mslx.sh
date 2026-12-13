#!/usr/bin/env bash
# 在 CNB 构建机（国内网络）检出指定 ref 的 MSLX 源码到工作区 MSLX-dev。
#
# 用法：cnb-clone-mslx.sh <ref> [期望 commit]
#   <ref>        dev 分支或版本 tag（如 v1.7.3）
#   [期望 commit] 可选；提供时核对实际 commit，不一致只告警（tag 被移动需要人工确认）
#
# 说明：CNB 构建机访问 github.com 可能失败或很慢，因此按「直连 → 代理 → tarball 归档」
# 的顺序回退；tarball 没有 git 元数据，无法核对 commit，只校验 SDK 工程存在。
set -eu

REF="${1:?用法: cnb-clone-mslx.sh <ref> [期望 commit]}"
EXPECTED="${2:-}"
TARGET="MSLX-dev"

rm -rf "$TARGET"

clone_ref() {
  for url in \
    https://github.com/MSLTeam/MSLX.git \
    https://gh-proxy.com/https://github.com/MSLTeam/MSLX.git \
    https://ghfast.top/https://github.com/MSLTeam/MSLX.git; do
    echo "==> try clone: $url (ref=$REF)"
    if git clone --depth 1 --branch "$REF" "$url" "$TARGET" 2>/dev/null; then
      return 0
    fi
    rm -rf "$TARGET"
  done
  return 1
}

fetch_tarball() {
  for ref_path in "refs/tags/$REF" "refs/heads/$REF"; do
    for url in \
      "https://codeload.github.com/MSLTeam/MSLX/tar.gz/$ref_path" \
      "https://ghfast.top/https://codeload.github.com/MSLTeam/MSLX/tar.gz/$ref_path"; do
      echo "==> try tarball: $url"
      mkdir -p "$TARGET"
      if curl -fL --retry 2 --connect-timeout 20 --max-time 900 -o /tmp/mslx-sdk.tar.gz "$url" \
        && tar -xzf /tmp/mslx-sdk.tar.gz -C "$TARGET" --strip-components=1; then
        rm -f /tmp/mslx-sdk.tar.gz
        return 0
      fi
      rm -rf "$TARGET" /tmp/mslx-sdk.tar.gz
    done
  done
  return 1
}

case "$REF" in
  v[0-9]*) fetch_tarball || clone_ref || { echo "ERROR: 获取 MSLX 源码失败（$REF）" >&2; exit 1; } ;;
  *) clone_ref || fetch_tarball || { echo "ERROR: 获取 MSLX 源码失败（$REF）" >&2; exit 1; } ;;
esac

test -f "$TARGET/MSLX.SDK/MSLX.SDK.csproj" || {
  echo "ERROR: 未找到 $TARGET/MSLX.SDK/MSLX.SDK.csproj" >&2
  exit 1
}

if [ -n "$EXPECTED" ]; then
  actual=$(git -C "$TARGET" rev-parse HEAD 2>/dev/null || echo unknown)
  if [ "$actual" = "unknown" ]; then
    echo "警告：tarball 检出没有 git 元数据，无法核对 commit（期望 $EXPECTED）" >&2
  elif [ "$actual" != "$EXPECTED" ]; then
    echo "警告：MSLX 源码 commit 与期望不一致：actual=$actual expected=$EXPECTED" >&2
  else
    echo "MSLX 源码 commit 校验通过：$actual"
  fi
fi
