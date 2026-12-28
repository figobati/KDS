import * as path from 'node:path';

/** tests/web 目录（support/ 的上一级）。 */
export const WEB_DIR = path.resolve(__dirname, '..');

/** 仓库根（tests/web → tests → 仓库根）。 */
export const REPO_ROOT = path.resolve(WEB_DIR, '..', '..');

/** 被测 Kds.Api 的监听端口（隔离端口，不是 :5000）。可用 KDS_WEB_PORT 覆盖。 */
export const HOST_PORT = Number(process.env.KDS_WEB_PORT ?? 5177);

/** 被测宿主根地址。 */
export const HOST_BASE_URL = `http://127.0.0.1:${HOST_PORT}`;

/** 运行时临时目录（每次 npm test 开头清空重建；已 gitignore）。 */
export const TMP_DIR = path.join(WEB_DIR, '.tmp');

/** 隔离 SQLite 的数据根（KDS_Kds__DataRoot；数据库 = <DATA_ROOT>/kds.db）。 */
export const DATA_ROOT = path.join(TMP_DIR, 'data');

/** globalSetup 写给 globalTeardown 的宿主状态（pid 等）。 */
export const HOST_STATE_FILE = path.join(TMP_DIR, 'host.json');
export const HOST_STDOUT_LOG = path.join(TMP_DIR, 'host.stdout.log');
export const HOST_STDERR_LOG = path.join(TMP_DIR, 'host.stderr.log');

/** Kds.Api 工程与 Release 产物。 */
export const API_PROJECT = path.join(REPO_ROOT, 'src', 'Kds.Api', 'Kds.Api.csproj');
export const API_EXE = path.join(REPO_ROOT, 'src', 'Kds.Api', 'bin', 'Release', 'net10.0', 'Kds.Api.exe');

/** 原型静态根（docs/ProtoType，app.html 所在目录）。 */
export const STATIC_ROOT = path.join(REPO_ROOT, 'docs', 'ProtoType');

/** 种子终端「大厅综合屏 SCR-ALL-01」= SeedIdentifiers.TerminalConfig("SCR-ALL-01")。 */
export const DEFAULT_TERMINAL_ID = '2cc4e7cb-dc62-5a7b-80ee-d6242bca3f9a';
