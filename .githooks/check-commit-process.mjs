import { execFileSync } from 'node:child_process';
import path from 'node:path';

function git(args) {
  return execFileSync('git', args, { encoding: 'utf8', maxBuffer: 32 * 1024 * 1024 }).trim();
}

function main() {
  const statusOut = git(['diff', '--cached', '--name-status']);
  if (!statusOut) {
    process.exit(0);
  }

  const lines = statusOut.split(/\r?\n/).filter(Boolean);
  const changedOther = [];
  let processStaged = false;

  for (const line of lines) {
    const parts = line.split('\t');
    const filePath = (parts[parts.length - 1] || '').replace(/\\/g, '/');
    if (filePath === 'process.md') {
      processStaged = true;
    } else if (filePath) {
      changedOther.push(filePath);
    }
  }

  if (changedOther.length === 0) {
    process.exit(0);
  }

  if (!processStaged) {
    console.error('\n[pre-commit 拦截] 检测到以下文件已暂存提交，但未同步更新并暂存 `process.md`：');
    for (const f of changedOther.slice(0, 15)) {
      console.error(`  - ${f}`);
    }
    if (changedOther.length > 15) {
      console.error(`  ... 等共 ${changedOther.length} 个文件`);
    }
    console.error('\n请先在 `process.md` 的「进度与变更日志」中记录本次改动，并执行 `git add process.md` 后再提交。\n');
    process.exit(1);
  }

  const diffOut = git(['diff', '--cached', '--unified=0', '--', ':/process.md']);
  const addedContentLines = diffOut
    .split(/\r?\n/)
    .filter((l) => l.startsWith('+') && !l.startsWith('+++'))
    .map((l) => l.slice(1).trim())
    .filter(Boolean);

  if (addedContentLines.length === 0) {
    console.error('\n[pre-commit 拦截] `process.md` 虽已暂存，但未检测到有效新增日志内容，请补充具体变更说明后再提交。\n');
    process.exit(1);
  }

  const repoRoot = git(['rev-parse', '--show-toplevel']);
  console.log(`[pre-commit 检查通过] 已检测到 \`${path.join(repoRoot, 'process.md')}\` 有效更新 (+${addedContentLines.length} 行)。`);
}

main();
