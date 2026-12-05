import { useCallback, useEffect, useRef, useState, type FormEvent } from 'react';
import { createRoot } from 'react-dom/client';
import {
  Activity, AudioLines, CircleStop, ClipboardList, Gamepad2, Gauge, Keyboard, Monitor, MousePointer2,
  Pause, Play, Radio, Settings2, ShieldCheck, Square, Terminal, Volume2, VolumeX, WifiOff,
} from 'lucide-react';

import {
  api, attachedConsole, connectEvents, describeError, INITIAL_TELEMETRY,
  type Deployment, type Driver, type Mode, type Preflight, type ServerEvent, type Telemetry,
} from './api';
import { DeploymentLog, ModeWizard, modeNames } from './deployment';
import { useLocalPreview, usePointerInput, useWebRtc } from './media';
import './styles.css';

const states: Record<string, string> = {
  IDLE: '就绪', RUNNING: '执行中', PAUSED: '暂停', MANUAL_TAKEOVER: '人工接管', EMERGENCY_STOP: '已急停',
};

type View = 'wizard' | 'console';
type RunCommand = 'start' | 'pause' | 'resume' | 'takeover' | 'stop';
type TaskCommand = 'run' | 'schedule' | 'cancel';

const taskStates = {
  idle: '就绪', queued: '等待执行', scheduled: '已调度', running: '执行中',
  succeeded: '已完成', failed: '失败', cancelled: '已取消',
};

interface TaskStatus {
  state: keyof typeof taskStates;
  name: string | null;
  stage: string | null;
  completed_stages: string[];
  next_run_at: string | null;
  error: string | null;
}

function Delay({ label, value }: { label: string; value: number | null }) {
  return <div className={`delay ${value != null && value > 200 ? 'late' : ''}`} title={value != null && value > 200 ? '超过 200 ms' : undefined}>
    <span>{label}</span><strong>{value == null ? '—' : Math.round(value)}</strong><small>ms</small>
  </div>;
}

function Toolbar({ telemetry, online, view, onNavigate, emergency }: {
  telemetry: Telemetry;
  online: boolean;
  view: View;
  onNavigate: (view: View) => void;
  emergency: () => void;
}) {
  return <header className="toolbar">
    <div className="toolbar-inner content-width">
      <div className="identity">
        <div className="brand-symbol"><AudioLines size={22} strokeWidth={2.25} /></div>
        <div><strong>Lumine Pilot</strong><span>游戏控制台</span></div>
      </div>
      <nav className="navigation" aria-label="主导航">
        <button type="button" className={view === 'console' ? 'active' : ''} onClick={() => onNavigate('console')}>控制台</button>
        <button type="button" className={view === 'wizard' ? 'active' : ''} onClick={() => onNavigate('wizard')}>模式向导</button>
      </nav>
      <div className="toolbar-actions">
        <div className={`connection ${online ? 'online' : ''}`}>
          {online ? <Radio size={14} /> : <WifiOff size={14} />}{online ? '已连接' : '未连接'}
        </div>
        <Delay label="RTT" value={telemetry.rtt_ms} />
        <Delay label="推理" value={telemetry.inference_ms} />
        <button type="button" className="button danger" onClick={emergency}><CircleStop size={18} />急停</button>
      </div>
    </div>
  </header>;
}

function InputHud({ telemetry }: { telemetry: Telemetry }) {
  const keys = new Set(telemetry.keys);
  const held = telemetry.keys.filter((key) => !['W', 'A', 'S', 'D'].includes(key));
  const moveX = Math.min(20, Math.max(-20, telemetry.dx / 5));
  const moveY = Math.min(20, Math.max(-20, telemetry.dy / 5));
  return <section className="panel input-panel" aria-label="按键与鼠标遥测">
    <div className="panel-heading"><h2><Keyboard size={17} /> 输入状态</h2><span className="subtle mono">30 Hz</span></div>
    <div className="input-readout">
      <div className="wasd" aria-label="WASD 键位">
        {['W', 'A', 'S', 'D'].map((key) => <kbd key={key} className={keys.has(key) ? 'pressed' : ''}>{key}</kbd>)}
      </div>
      <div className="relative-vector" aria-hidden="true">
        <MousePointer2 size={18} style={{ transform: `translate(${moveX}px, ${moveY}px)` }} />
      </div>
      <dl className="vector-values mono">
        <div><dt>ΔX</dt><dd>{telemetry.dx}</dd></div>
        <div><dt>ΔY</dt><dd>{telemetry.dy}</dd></div>
        <div><dt>滚轮</dt><dd>{telemetry.wheel}</dd></div>
      </dl>
    </div>
    {held.length > 0 && <div className="held-keys" aria-label="其他按住的键">{held.map((key) => <kbd key={key}>{key}</kbd>)}</div>}
  </section>;
}

function ThoughtStream({ thoughts }: { thoughts: string[] }) {
  const log = useRef<HTMLDivElement | null>(null);
  useEffect(() => { if (log.current) log.current.scrollTop = log.current.scrollHeight; }, [thoughts]);
  return <section className="panel thought-panel">
    <div className="panel-heading"><h2><Activity size={17} /> 模型思考</h2></div>
    <div className="thought-log" role="log" aria-label="模型思考" ref={log}>
      {thoughts.length ? thoughts.map((thought, index) => <p key={`${thought}-${index}`}>{thought}</p>) : <p className="subtle">等待模型输出</p>}
    </div>
  </section>;
}

function ControlConsole({ telemetry, job, thoughts, busy, command, openWizard, notice }: {
  telemetry: Telemetry;
  job: Deployment | null;
  thoughts: string[];
  busy: boolean;
  command: (command: RunCommand, prompt?: string) => Promise<void>;
  openWizard: () => void;
  notice: (text: string | null) => void;
}) {
  const [prompt, setPrompt] = useState('观察当前画面，按任务指示继续操作。');
  const [muted, setMuted] = useState(true);
  const [preflight, setPreflight] = useState<Preflight | null>(null);
  const [diagnosing, setDiagnosing] = useState(false);
  const [instruction, setInstruction] = useState('');
  const [sending, setSending] = useState(false);
  const [taskYaml, setTaskYaml] = useState('');
  const [taskStatus, setTaskStatus] = useState<TaskStatus | null>(null);
  const [savingTasks, setSavingTasks] = useState(false);
  const [tab, setTab] = useState<'tasks' | 'deployment'>('tasks');
  const stage = useRef<HTMLDivElement | null>(null);
  const video = useRef<HTMLVideoElement | null>(null);
  const manual = telemetry.state === 'MANUAL_TAKEOVER';
  const remote = telemetry.mode === 'linux' && telemetry.backend === 'native';
  const webRtc = useWebRtc(video, remote);
  const pointer = usePointerInput(stage, manual);
  const preview = useLocalPreview(!remote && telemetry.preview);
  const gameActive = ['RUNNING', 'PAUSED', 'MANUAL_TAKEOVER'].includes(telemetry.state);
  const taskActive = taskStatus && ['queued', 'scheduled', 'running'].includes(taskStatus.state);

  useEffect(() => {
    const controller = new AbortController();
    void api<{ yaml: string }>('/api/tasks', 'GET', undefined, controller.signal).then((tasks) => setTaskYaml(tasks.yaml)).catch(() => null);
    return () => controller.abort();
  }, []);

  useEffect(() => {
    if (tab !== 'tasks' || savingTasks) return;
    const pending = new AbortController();
    let timer: number | undefined;
    async function pollStatus() {
      try {
        const status = await api<TaskStatus>('/api/tasks/status', 'GET', undefined, pending.signal);
        if (!pending.signal.aborted) setTaskStatus(status);
      } catch {
        if (!pending.signal.aborted) setTaskStatus(null);
      } finally {
        if (!pending.signal.aborted) timer = window.setTimeout(() => void pollStatus(), 1000);
      }
    }
    void pollStatus();
    return () => { pending.abort(); window.clearTimeout(timer); };
  }, [tab, savingTasks]);

  const runPreflight = async () => {
    setDiagnosing(true);
    try {
      setPreflight(await api<Preflight>('/api/preflight'));
    } catch (failure) {
      notice(describeError(failure));
    } finally {
      setDiagnosing(false);
    }
  };

  const direct = async (event: FormEvent<HTMLFormElement>) => {
    event.preventDefault();
    if (!instruction.trim()) return;
    setSending(true);
    try {
      await api('/api/director', 'POST', { instruction: instruction.trim() });
      setInstruction('');
      notice('导演指令已提交');
    } catch (failure) {
      notice(describeError(failure));
    } finally {
      setSending(false);
    }
  };

  const changeTasks = async (action?: TaskCommand) => {
    setSavingTasks(true);
    try {
      if (action !== 'cancel') await api('/api/tasks', 'PUT', { yaml: taskYaml });
      if (action) setTaskStatus(await api<TaskStatus>(`/api/tasks/${action}`, 'POST', action === 'cancel' ? undefined : {}));
      else notice('任务队列已保存');
    } catch (failure) {
      notice(describeError(failure));
    } finally {
      setSavingTasks(false);
    }
  };

  const toggleHud = async () => {
    try { await api('/api/hud', 'PUT', { visible: !telemetry.hud_visible }); }
    catch (failure) { notice(describeError(failure)); }
  };

  return <main className="console content-width">
    <div className="console-heading">
      <div><h1>游戏控制台</h1><div className="console-mode">{modeNames[telemetry.mode]}<span>·</span>{telemetry.backend === 'mock' ? '模拟环境' : '实机环境'}</div></div>
      <div className="heading-actions"><span className={`run-state ${telemetry.state.toLowerCase()}`}>{states[telemetry.state] ?? telemetry.state}</span>
        <button type="button" className="button" onClick={openWizard}><Settings2 size={16} /> 配置模式</button>
      </div>
    </div>
    {telemetry.error && <p className="error-message" role="alert">{telemetry.error}</p>}
    <div className="console-grid">
      <div className="game-column">
        <section className="panel game-panel" aria-label="游戏画面">
          <div className="panel-heading"><h2><Monitor size={17} /> 游戏画面</h2>
            <div className="screen-actions">
              {remote && <button type="button" className="button compact" onClick={() => webRtc.state === 'disconnected' ? void webRtc.connect() : webRtc.disconnect()}>
                <Radio size={15} />{webRtc.state === 'disconnected' ? '连接 WebRTC' : '断开 WebRTC'}</button>}
              {remote && webRtc.state === 'live' && <button type="button" className="button icon-button" aria-label={muted ? '播放声音' : '静音'} onClick={() => setMuted(!muted)}>{muted ? <VolumeX size={17} /> : <Volume2 size={17} />}</button>}
              <button type="button" className={`button compact ${manual ? 'active-button' : ''}`} aria-pressed={manual} disabled={!gameActive || busy} onClick={() => void command(manual ? 'pause' : 'takeover')}>
                <Gamepad2 size={16} />{manual ? '结束接管' : '人工接管'}</button>
            </div>
          </div>
          <div className={`viewport ${pointer.locked ? 'capturing' : ''}`} ref={stage}>
            <video ref={video} autoPlay playsInline muted={muted} className={remote && webRtc.state === 'live' ? 'screen-media' : 'hidden'} />
            {!remote && preview && <img className="screen-media" src={preview} alt="本地游戏画面" />}
            {(!remote && !preview || remote && webRtc.state !== 'live') && <div className="viewport-empty">
              <Monitor size={36} strokeWidth={1.25} />
              <span>{remote && webRtc.state === 'connecting' ? '正在连接 WebRTC' : '等待游戏画面'}</span>
            </div>}
            {manual && !pointer.locked && <div className="capture-layer">
              <button className="button primary" type="button" onClick={() => void pointer.lock()}><MousePointer2 size={17} /> 捕获鼠标与键盘</button>
            </div>}
            {pointer.locked && <div className="pointer-banner">人工接管 · Esc 释放鼠标</div>}
          </div>
          <div className="screen-footer">
            <span className="mono">1920 × 1080</span><span>{remote ? 'WebRTC' : '本地预览'}</span>
            {telemetry.mode === 'split' && telemetry.backend === 'native' && <button className="toggle" role="switch" aria-checked={telemetry.hud_visible} type="button" onClick={() => void toggleHud()}><span /> 桌面 HUD</button>}
          </div>
          {(webRtc.error || pointer.error) && <p className="error-message" role="alert">{webRtc.error || pointer.error}</p>}
        </section>
        <section className="panel transport-panel">
          <div className="panel-heading"><h2><Gauge size={17} /> 推理控制</h2>
            <button type="button" className="button compact" disabled={diagnosing} onClick={() => void runPreflight()}><ShieldCheck size={16} /> {diagnosing ? '检查中' : '环境检查'}</button>
          </div>
          <form className="form-body" onSubmit={(event) => { event.preventDefault(); void command('start', prompt); }}>
            <label className="field"><span>系统提示词</span><textarea value={prompt} onChange={(event) => setPrompt(event.target.value)} rows={2} required /></label>
            <div className="actions">
              <button type="submit" className="button primary" disabled={busy || telemetry.state !== 'IDLE' || !prompt.trim()}><Play size={16} /> 启动推理</button>
              <button type="button" className="button" disabled={busy || !gameActive} onClick={() => void command(telemetry.state === 'PAUSED' ? 'resume' : 'pause')}>
                {telemetry.state === 'PAUSED' ? <><Play size={16} /> 继续</> : <><Pause size={16} /> 暂停</>}</button>
              <button type="button" className="button" disabled={busy || telemetry.state === 'IDLE'} onClick={() => void command('stop')}><Square size={15} /> 收尾</button>
            </div>
          </form>
          {preflight && <ul className="preflight-checks" aria-label="环境检查结果">
            {preflight.checks.map((check) => <li key={check.name} className={check.passed ? 'passed' : 'failed'}><strong>{check.passed ? '通过' : '需检查'}</strong> <span>{check.name}</span><small>{check.detail}</small></li>)}
          </ul>}
        </section>
      </div>
      <aside className="telemetry-column" aria-label="遥测与任务">
        <ThoughtStream thoughts={thoughts} />
        <InputHud telemetry={telemetry} />
        <section className="panel director-panel">
          <div className="panel-heading"><h2><Radio size={17} /> 导演指令</h2></div>
          <form className="inset-form" onSubmit={(event) => void direct(event)}>
            <textarea aria-label="临时导演指令" value={instruction} onChange={(event) => setInstruction(event.target.value)} placeholder="给模型一条临时指令" rows={2} />
            <button type="submit" className="button compact" disabled={!instruction.trim() || sending}>发送指令</button>
          </form>
        </section>
        <section className="panel task-panel">
          <div className="segments panel-tabs" role="group" aria-label="任务与部署">
            <button type="button" aria-pressed={tab === 'tasks'} onClick={() => setTab('tasks')}><ClipboardList size={16} /> 任务队列</button>
            <button type="button" aria-pressed={tab === 'deployment'} onClick={() => setTab('deployment')}><Terminal size={16} /> 部署日志</button>
          </div>
          {tab === 'tasks' ? <form className="inset-form" onSubmit={(event) => { event.preventDefault(); void changeTasks(); }}>
            <textarea aria-label="任务队列 YAML" className="code" value={taskYaml} onChange={(event) => setTaskYaml(event.target.value)} placeholder="任务 YAML" rows={6} spellCheck={false} />
            <div className="actions">
              <button className="button compact" disabled={savingTasks} type="submit">保存任务</button>
              <button className="button compact primary" disabled={savingTasks || !!taskActive || !taskYaml.trim()} type="button" onClick={() => void changeTasks('run')}>运行</button>
              <button className="button compact" disabled={savingTasks || !!taskActive || !taskYaml.trim()} type="button" onClick={() => void changeTasks('schedule')}>Cron 调度</button>
              <button className="button compact" disabled={savingTasks || !taskActive} type="button" onClick={() => void changeTasks('cancel')}>取消</button>
            </div>
            <div className="console-mode" role="status">
              {taskStatus ? <>
                <strong className={`log-status ${taskStatus.state}`}>{taskStates[taskStatus.state]}</strong>
                {taskStatus.name && <> · {taskStatus.name}</>}
                {taskStatus.stage && <> · {taskStatus.stage}</>}
                {taskStatus.completed_stages.length > 0 && <div>已完成 {taskStatus.completed_stages.length} 个阶段</div>}
                {taskStatus.next_run_at && <div>下次运行 <time dateTime={taskStatus.next_run_at}>{new Date(taskStatus.next_run_at).toLocaleString()}</time></div>}
              </> : '暂未获取任务状态'}
            </div>
            {taskStatus?.error && <p className="error-message" role="alert">{taskStatus.error}</p>}
          </form> : <DeploymentLog job={job} embedded />}
        </section>
      </aside>
    </div>
  </main>;
}

function App() {
  const [view, setView] = useState<View>(() => attachedConsole || sessionStorage.getItem('lumine-view') === 'console' ? 'console' : 'wizard');
  const [telemetry, setTelemetry] = useState<Telemetry>(INITIAL_TELEMETRY);
  const [thoughts, setThoughts] = useState<string[]>([]);
  const [online, setOnline] = useState(false);
  const [busy, setBusy] = useState(false);
  const [notice, setNotice] = useState<string | null>(null);
  const [job, setJob] = useState<Deployment | null>(null);
  const lastThought = useRef<string | null>(null);

  const updateTelemetry = useCallback((next: Telemetry) => {
    setTelemetry(next);
    const thought = next.thought;
    if (thought && thought !== lastThought.current) {
      setThoughts((history) => [...history.slice(-39), thought]);
    }
    lastThought.current = thought;
  }, []);

  const onNavigate = (next: View) => {
    sessionStorage.setItem('lumine-view', next);
    setView(next);
  };

  useEffect(() => {
    let active = true;
    let socket: WebSocket | undefined;
    let timer: number | undefined;
    let retry = 500;
    const pending = new AbortController();
    void api<Telemetry>('/api/telemetry', 'GET', undefined, pending.signal)
      .then((next) => { if (active) updateTelemetry(next); }).catch(() => null);

    function subscribe() {
      if (!active) return;
      socket = connectEvents();
      socket.onopen = () => { retry = 500; setOnline(true); };
      socket.onmessage = (message) => {
        try {
          const event = JSON.parse(String(message.data)) as ServerEvent;
          if (event.type === 'telemetry') updateTelemetry(event.data);
          else if (event.type === 'deployment') setJob((current) => (
            event.data.find((deployment) => deployment.id === current?.id) ?? current ?? event.data.at(-1) ?? null
          ));
        } catch {
          // A subsequent snapshot can restore the status display.
        }
      };
      socket.onclose = () => {
        if (!active) return;
        setOnline(false);
        timer = window.setTimeout(subscribe, retry);
        retry = Math.min(retry * 2, 5000);
      };
    }
    subscribe();
    return () => {
      active = false;
      pending.abort();
      window.clearTimeout(timer);
      socket?.close();
    };
  }, [updateTelemetry]);

  const jobId = job?.id;
  const jobActive = job?.state === 'running' || job?.state === 'pending';
  useEffect(() => {
    if (!jobId || !jobActive) return;
    const pending = new AbortController();
    let timer: number | undefined;
    async function poll() {
      try {
        const next = await api<Deployment>(`/api/deploy/${jobId}`, 'GET', undefined, pending.signal);
        if (pending.signal.aborted) return;
        setJob((current) => current?.id === next.id && ['pending', 'running'].includes(current.state) ? next : current);
      } catch {
        if (!pending.signal.aborted) setNotice('部署状态暂时无法读取');
      } finally {
        if (!pending.signal.aborted) timer = window.setTimeout(() => void poll(), 800);
      }
    }
    void poll();
    return () => { pending.abort(); window.clearTimeout(timer); };
  }, [jobId, jobActive]);

  useEffect(() => {
    if (!notice) return;
    const timer = window.setTimeout(() => setNotice(null), 6000);
    return () => window.clearTimeout(timer);
  }, [notice]);

  const command = async (action: RunCommand, system_prompt?: string) => {
    setBusy(true);
    setNotice(null);
    try {
      const next = await api<Telemetry>(`/api/control/${action}`, 'POST', system_prompt === undefined ? undefined : { system_prompt });
      updateTelemetry(next);
    } catch (failure) {
      setNotice(describeError(failure));
    } finally {
      setBusy(false);
    }
  };

  const emergency = async () => {
    try {
      updateTelemetry(await api<Telemetry>('/api/emergency-stop', 'POST'));
      setNotice('已发出急停');
    } catch (failure) {
      setNotice(describeError(failure));
    }
  };

  const connect = async (mode: Mode, backend: Driver, model_url?: string, model_token?: string) => {
    updateTelemetry(await api<Telemetry>('/api/mode', 'POST', { mode, backend, model_url, model_token }));
    setThoughts([]);
    onNavigate('console');
  };

  return <>
    <Toolbar telemetry={telemetry} view={view} online={online} onNavigate={onNavigate} emergency={() => void emergency()} />
    {view === 'wizard' ? <ModeWizard activeMode={telemetry.mode} job={job} setJob={setJob} connect={connect} onReturn={() => onNavigate('console')} /> :
      <ControlConsole telemetry={telemetry} job={job} thoughts={thoughts} busy={busy} command={command} notice={setNotice} openWizard={() => onNavigate('wizard')} />}
    {notice && <aside className="notification" role="status"><span>{notice}</span><button type="button" onClick={() => setNotice(null)} aria-label="关闭通知">×</button></aside>}
  </>;
}

const container = document.getElementById('root');
if (!container) throw new Error('Missing root container');
createRoot(container).render(<App />);
