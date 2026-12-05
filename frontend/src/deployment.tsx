import { useState, type FormEvent, type HTMLInputTypeAttribute } from 'react';
import { Cable, Cloud, Copy, Cpu, Laptop, Server, Terminal } from 'lucide-react';

import { api, describeError, type Deployment, type Driver, type Mode } from './api';

interface Pairing {
  pair_id: string;
  command: string;
}

interface WizardProps {
  activeMode: Mode;
  job: Deployment | null;
  setJob: (job: Deployment) => void;
  connect: (mode: Mode, backend: Driver, modelUrl?: string, modelToken?: string) => Promise<void>;
  onReturn: () => void;
}

export const modeNames: Record<Mode, string> = { split: '分离穿透', linux: 'Linux 单卡容器' };

const jobLabels: Record<Deployment['state'], string> = {
  pending: '等待开始', running: '部署中', succeeded: '部署成功', failed: '部署失败',
};

function Field({ label, name, placeholder, type, required, initial }: {
  label: string;
  name: string;
  placeholder?: string;
  type?: HTMLInputTypeAttribute;
  required?: boolean;
  initial?: string;
}) {
  return <label className="field">
    <span>{label}</span>
    <input name={name} type={type ?? 'text'} placeholder={placeholder} required={required} defaultValue={initial} autoComplete="off" />
  </label>;
}

function formPayload(form: HTMLFormElement): Record<string, string | number | boolean | string[]> {
  const data = new FormData(form);
  const payload: Record<string, string | number | boolean | string[]> = {};
  const numbers = new Set(['port', 'webui_port', 'local_port', 'max_len']);
  const secrets = new Set(['password', 'passphrase', 'model_token', 'hf_token']);
  for (const [name, value] of data.entries()) {
    if (typeof value !== 'string' || value.trim() === '') continue;
    if (numbers.has(name)) {
      const number = Number(value);
      if (!Number.isSafeInteger(number) || number < 1) throw new Error(`${name} 必须为正整数`);
      payload[name] = number;
    } else if (name === 'remember_credentials' || name === 'director_inject') {
      payload[name] = true;
    } else if (name === 'webrtc_hosts') {
      payload[name] = value.split(',').map((host) => host.trim()).filter(Boolean);
    } else {
      payload[name] = secrets.has(name) ? value : value.trim();
    }
  }
  return payload;
}

function remoteConsole(url: string | null | undefined): string | undefined {
  if (!url) return undefined;
  try {
    const address = new URL(url);
    if (['http:', 'https:'].includes(address.protocol) && !address.username && !address.password) return address.href;
  } catch {
    return undefined;
  }
  return undefined;
}

export function DeploymentLog({ job, embedded = false }: { job: Deployment | null; embedded?: boolean }) {
  const consoleUrl = remoteConsole(job?.webui_url);
  return <section className="panel deployment-log" aria-label="部署日志">
    {(!embedded || job) && <div className="panel-heading">
      {!embedded && <h2><Terminal size={17} /> 部署日志</h2>}
      {job && <span className={`log-status ${job.state}`}>{jobLabels[job.state]}</span>}
    </div>}
    <pre role="log" aria-label="SSH 和隧道输出">{job?.logs.length ? job.logs.join('\n') : '等待部署任务'}</pre>
    {job?.error && <p className="error-message" role="alert">{job.error}</p>}
    {consoleUrl && job?.state === 'succeeded' && <a className="button primary" href={consoleUrl} rel="noreferrer">打开远程控制台</a>}
  </section>;
}

function ModelOptions({ mode }: { mode: Mode }) {
  return <>
    <Field name="model_path" label="远端模型路径" placeholder="/models/Lumine2" />
    <Field name="max_len" label="上下文长度" placeholder={mode === 'linux' ? '24 GB 显卡可设 65536' : '131072'} type="number" />
    {mode === 'split' && <>
      <Field name="model_repo" label="模型仓库" placeholder="LumineResearch/Lumine2" />
      <Field name="hf_endpoint" label="Hugging Face 镜像" placeholder="https://huggingface.co" />
      <Field name="hf_token" label="Hugging Face 令牌" type="password" />
      <Field name="local_port" label="本地 EasyTier 端口" type="number" initial="18000" />
      <Field name="easytier_executable" label="EasyTier 可执行文件" placeholder="easytier-core" />
    </>}
  </>;
}

export function ModeWizard({ activeMode, job, setJob, connect, onReturn }: WizardProps) {
  const [mode, setMode] = useState<Mode>(activeMode);
  const [method, setMethod] = useState<'connect' | 'ssh' | 'pair'>('connect');
  const [pairing, setPairing] = useState<Pairing | null>(null);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [copied, setCopied] = useState(false);

  const ssh = async (event: FormEvent<HTMLFormElement>) => {
    event.preventDefault();
    const form = event.currentTarget;
    await action(async () => setJob(await api<Deployment>(`/api/deploy/${mode}`, 'POST', formPayload(form))));
  };

  const prepare = async (event: FormEvent<HTMLFormElement>) => {
    event.preventDefault();
    const form = event.currentTarget;
    await action(async () => {
      setPairing(await api<Pairing>('/api/pair/prepare', 'POST', formPayload(form)));
      setCopied(false);
    });
  };

  const complete = async (event: FormEvent<HTMLFormElement>) => {
    event.preventDefault();
    if (!pairing) return;
    const descriptor = String(new FormData(event.currentTarget).get('descriptor')).trim();
    await action(async () => {
      const next = await api<Deployment>('/api/pair/complete', 'POST', { pair_id: pairing.pair_id, descriptor });
      setJob(next);
      setPairing(null);
    });
  };

  const manualConnect = async (event: FormEvent<HTMLFormElement>) => {
    event.preventDefault();
    const data = new FormData(event.currentTarget);
    const url = String(data.get('model_url') ?? '').trim();
    const token = String(data.get('model_token') ?? '');
    await action(() => connect(mode, 'native', url || undefined, token || undefined));
  };

  const action = async (operation: () => Promise<void>) => {
    setBusy(true);
    setError(null);
    try {
      await operation();
    } catch (failure) {
      setError(describeError(failure));
    } finally {
      setBusy(false);
    }
  };

  const changeMode = (next: Mode) => {
    if (mode === next) return;
    setMode(next);
    setMethod(next === 'split' ? 'connect' : 'ssh');
    setPairing(null);
    setError(null);
  };

  return <main className="wizard content-width">
    <div className="wizard-heading">
      <div><h1>选择运行模式</h1><p>连接推理服务，或者部署新的游戏环境。</p></div>
      <button className="button" onClick={onReturn}>返回控制台</button>
    </div>
    <div className="mode-cards" role="group" aria-label="运行模式">
      <button type="button" className={`mode-card ${mode === 'split' ? 'selected' : ''}`} aria-pressed={mode === 'split'} onClick={() => changeMode('split')}>
        <div className="mode-icon"><Laptop size={25} /></div>
        <div><strong>分离穿透</strong><p>Windows 本地运行游戏，远端 Linux GPU 推理</p><span>EasyTier · Cloudflare Tunnel</span></div>
      </button>
      <button type="button" className={`mode-card ${mode === 'linux' ? 'selected' : ''}`} aria-pressed={mode === 'linux'} onClick={() => changeMode('linux')}>
        <div className="mode-icon"><Server size={25} /></div>
        <div><strong>Linux 单卡容器</strong><p>同一张 NVIDIA GPU 运行推理与 Gamescope</p><span>Docker · PipeWire · WebRTC</span></div>
      </button>
    </div>
    <div className="wizard-grid">
      <section className="panel setup-panel" aria-label="连接设置">
        <div className="panel-heading"><h2><Cable size={17} /> 连接设置</h2></div>
        <div className="segments" role="group" aria-label="连接方式">
          <button type="button" aria-pressed={method === 'connect'} onClick={() => setMethod('connect')}>已有服务</button>
          <button type="button" aria-pressed={method === 'ssh'} onClick={() => setMethod('ssh')}>SSH 部署</button>
          {mode === 'split' && <button type="button" aria-pressed={method === 'pair'} onClick={() => setMethod('pair')}>无入站配对</button>}
        </div>
        {error && <p className="error-message" role="alert">{error}</p>}
        {method === 'connect' && <form className="form-body" onSubmit={(event) => void manualConnect(event)}>
          <Field name="model_url" label="推理服务地址" placeholder="http://127.0.0.1:8000" type="url" />
          <Field name="model_token" label="服务令牌" placeholder="启用了 Bearer 认证时填写" type="password" />
          <div className="actions">
            <button className="button primary" disabled={busy} type="submit">连接并进入控制台</button>
          </div>
        </form>}
        {method === 'ssh' && <form className="form-body" onSubmit={(event) => void ssh(event)}>
          <div className="form-columns">
            <Field name="host" label="SSH 主机" placeholder="gpu.example.com" required />
            <Field name="port" label="SSH 端口" type="number" initial="22" required />
            <Field name="username" label="SSH 用户名" placeholder="ubuntu" />
            <Field name="password" label="SSH 密码" type="password" />
          </div>
          <details>
            <summary>SSH 与部署选项</summary>
            <div className="form-columns details-body">
              <Field name="known_hosts" label="known_hosts 路径" placeholder="~/.ssh/known_hosts" />
              <Field name="private_key" label="私钥路径" placeholder="~/.ssh/id_ed25519" />
              <Field name="passphrase" label="私钥口令" type="password" />
              <Field name="credential_ref" label="凭据名称" placeholder="game-gpu" />
              <ModelOptions mode={mode} />
              {mode === 'linux' && <>
                <Field name="webui_host" label="控制台地址" placeholder="gpu.example.com" />
                <Field name="webui_port" label="控制台端口" type="number" initial="8765" />
                <Field name="webrtc_hosts" label="WebRTC 地址" placeholder="IP 或域名，以逗号分隔" />
                <Field name="install_root" label="远端安装目录" placeholder="~/.local/share/lumine-pilot/linux" />
                <Field name="project_name" label="Compose 项目名称" placeholder="lumine-pilot" />
                <label className="checkbox"><input type="checkbox" name="director_inject" /> 启用导演指令补丁</label>
              </>}
              <label className="checkbox"><input type="checkbox" name="remember_credentials" /> 保存到系统凭据库</label>
            </div>
          </details>
          <button className="button primary fit" disabled={busy} type="submit"><Server size={16} /> 开始 SSH 部署</button>
        </form>}
        {method === 'pair' && (pairing ? <div className="form-body">
          <label className="field"><span>在远端 Linux 运行</span><textarea className="code" readOnly rows={4} value={pairing.command} /></label>
          <button className="button fit" onClick={() => void action(async () => {
            await navigator.clipboard.writeText(pairing.command);
            setCopied(true);
          })}><Copy size={16} />{copied ? '已复制' : '复制引导命令'}</button>
          <form className="form-body flush" onSubmit={(event) => void complete(event)}>
            <label className="field"><span>远端配对回执</span><textarea className="code" name="descriptor" placeholder="LUMINE_PAIR …" rows={3} required /></label>
            <button className="button primary fit" disabled={busy} type="submit">完成配对</button>
          </form>
        </div> : <form className="form-body" onSubmit={(event) => void prepare(event)}>
          <div className="form-columns"><ModelOptions mode={mode} /></div>
          <button className="button primary fit" disabled={busy} type="submit"><Cloud size={16} /> 生成引导命令</button>
        </form>)}
      </section>
      <div className="wizard-side">
        <DeploymentLog job={job} />
        <button className="button fit" disabled={busy} type="button" onClick={() => void action(() => connect(mode, 'mock'))}><Cpu size={16} /> 进入模拟控制台</button>
      </div>
    </div>
  </main>;
}
