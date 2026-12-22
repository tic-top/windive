import { createHash } from 'node:crypto';
import { existsSync, mkdirSync, readFileSync, readdirSync, rmSync, statSync, writeFileSync } from 'node:fs';
import { readFile, stat } from 'node:fs/promises';
import { join } from 'node:path';

const publish = process.argv.slice(2);
const mode = publish.includes('-p:DesktopApp=true') ? 'desktop' : 'console';
const runtime = publish.includes('-r') ? publish[publish.indexOf('-r') + 1] : 'win-x64';
if (!['win-x64', 'win-arm64'].includes(runtime)) throw new Error('Expected win-x64 or win-arm64');
const name = `dev-${mode}-${runtime.slice(4)}`;
const output = join('bin', name);
const stamp = join('obj', `${name}.json`);
const assets = 'obj/project.assets.json';
const core = '../../core';
const nativeFiles = ['SkydiveCore.dll', 'NativeVideo.exe'];
const externalRtc = process.env.WINDIVE_RTC_EXTERNAL_BUILD === '1';

function files(directory) {
    return readdirSync(directory, { withFileTypes: true }).flatMap(entry => {
        const path = join(directory, entry.name);
        if (entry.isFile()) return [path];
        if (!entry.isDirectory() || /^(bin|obj|\.git)$/i.test(entry.name)) return [];
        return files(path);
    });
}

async function digest(paths) {
    const hash = createHash('sha256');
    const contents = await Promise.all(paths.sort().map(path => readFile(path)));
    paths.forEach((path, index) => hash.update(path).update('\0').update(contents[index]).update('\0'));
    return hash.digest('hex');
}

async function fingerprint(paths) {
    const entries = await Promise.all(paths.sort().map(async path => {
        const info = await stat(path);
        return [path, info.size, info.mtimeMs];
    }));
    return JSON.stringify(entries);
}

async function inputs() {
    const shared = [...new Set([...readFileSync('OpenSkydive.csproj', 'utf8')
        .matchAll(/(?:Include="|<ApplicationIcon>)(\.\.\/\.\.\/[^"<]+)/g)].map(match => match[1]))];
    const sources = files('.');
    const config = ['.', '..', '../..'].flatMap(directory => readdirSync(directory)
        .filter(name => /^(Directory\..+\.(props|targets)|global\.json|nuget\.config)$/i.test(name))
        .map(name => join(directory, name)));
    const project = digest([...new Set([...config, 'BuildNative.cmd', 'BuildDev.mjs',
        ...sources.filter(path => /\.(csproj|props|targets|lock\.json)$/i.test(path))])]);
    const managed = digest([...shared, 'third_party/tailremote/LICENSE',
        ...sources.filter(path => /\.(cs|resx)$/i.test(path))]);
    const coreSources = [...files(`${core}/src`), ...files(`${core}/include`),
        `${core}/Cargo.toml`, `${core}/Cargo.lock`, `${core}/build.rs`];
    const native = digest([...coreSources,
        ...sources.filter(path => /\.(cpp|h|mak|cmd|mjs)$/i.test(path))]);
    const rtc = externalRtc ? null : digest([...coreSources, ...files('../tailrtc/src'), 'BuildRtc.cmd', 'BuildTarget.cmd',
        '../tailrtc/Cargo.toml', '../tailrtc/Cargo.lock', '../tailrtc/build.rs', '../tailrtc/build.mjs', '../tailrtc/packetizer.c']);
    const environment = ['PATH', 'VCToolsVersion', 'WindowsSDKVersion', 'CL', '_CL_', 'LINK', 'INCLUDE', 'LIB',
        'RUSTFLAGS', 'RUSTUP_TOOLCHAIN', 'NUGET_PACKAGES', 'DOTNET_ROOT'].map(name => process.env[name]);
    const tools = createHash('sha256').update(JSON.stringify([publish, environment])).digest('hex');
    const [projectHash, managedHash, nativeHash, rtcHash] = await Promise.all([project, managed, native, rtc]);
    return { project: projectHash, managed: managedHash, native: nativeHash, tools, rtc: rtcHash };
}

async function run(command, args) {
    const { spawn } = await import('node:child_process');
    return new Promise((resolve, reject) => {
        const child = spawn(command, args, { stdio: 'inherit' });
        child.on('error', reject);
        child.on('exit', code => code === 0 ? resolve() : reject(new Error(`${command} exited with ${code}`)));
    });
}

async function parallel(jobs) {
    const results = await Promise.allSettled(jobs);
    for (const result of results) if (result.status === 'rejected') throw result.reason;
}

async function buildNative() {
    const batch = (...args) => run('cmd.exe', ['/d', '/c', 'call', ...args, output, '--dev']);
    await parallel([batch('.\\BuildCore.cmd'), batch('.\\BuildGpu.cmd', 'VideoObjects')]);
    await batch('.\\BuildGpu.cmd', 'NativeVideo');
}

const previous = existsSync(stamp) ? JSON.parse(readFileSync(stamp, 'utf8')) : {};
const outputs = () => fingerprint(files(output));
const [current, before, restored] = await Promise.all([
    inputs(), existsSync(output) && outputs(), existsSync(assets) && digest([assets])
]);
const intact = previous.tools === current.tools && previous.outputs === before;
const restore = previous.project !== current.project || previous.tools !== current.tools ||
    !restored || previous.assets !== restored;
const jobs = [];
if (!intact || previous.native !== current.native) {
    jobs.push(buildNative);
}
if (!intact || restore || previous.managed !== current.managed) {
    jobs.push(() => run('dotnet', [...publish, '-o', output, ...(restore ? [] : ['--no-restore'])]));
}
if (!externalRtc && (!intact || previous.rtc !== current.rtc)) {
    jobs.push(() => run('cmd.exe', ['/d', '/c', 'call', '.\\BuildRtc.cmd', output, '--dev']));
}
if (jobs.length) {
    mkdirSync(output, { recursive: true });
    rmSync(stamp, { force: true });
    await parallel(jobs.map(job => job()));
    for (const name of ['OpenSkydive.exe', 'OpenSkydive.dll', ...nativeFiles]) statSync(join(output, name));
    if (!externalRtc) statSync(join(output, 'windive-rtc.exe'));
    if (JSON.stringify(current) !== JSON.stringify(await inputs())) throw new Error('Inputs changed during build. Rebuild.');
    writeFileSync(stamp, JSON.stringify({ ...current, outputs: await outputs(), assets: await digest([assets]) }));
}
console.log(`${jobs.length ? 'Built' : 'Up to date'}: ${join(output, 'OpenSkydive.exe')}`);
