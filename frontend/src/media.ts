import { useCallback, useEffect, useRef, useState, type RefObject } from 'react';

import { api, apiFetch, describeError } from './api';

export function useLocalPreview(enabled: boolean): string | null {
  const [image, setImage] = useState<string | null>(null);
  useEffect(() => {
    if (!enabled) {
      setImage(null);
      return;
    }
    const controller = new AbortController();
    let url: string | null = null;
    let timer: number | undefined;
    async function refresh(): Promise<void> {
      try {
        const response = await apiFetch('/api/preview', { cache: 'no-store', signal: controller.signal });
        const blob = await response.blob();
        if (controller.signal.aborted || blob.size === 0) return;
        if (!blob.type.startsWith('image/')) return;
        const next = URL.createObjectURL(blob);
        setImage(next);
        if (url) URL.revokeObjectURL(url);
        url = next;
      } catch {
        if (!controller.signal.aborted) setImage(null);
      } finally {
        if (!controller.signal.aborted) timer = window.setTimeout(() => void refresh(), 200);
      }
    }
    void refresh();
    return () => {
      controller.abort();
      window.clearTimeout(timer);
      if (url) URL.revokeObjectURL(url);
      setImage(null);
    };
  }, [enabled]);
  return image;
}

function gatherCandidates(peer: RTCPeerConnection, signal: AbortSignal): Promise<void> {
  if (peer.iceGatheringState === 'complete') return Promise.resolve();
  return new Promise<void>((resolve, reject) => {
    const cleanup = () => {
      clearTimeout(timer);
      peer.removeEventListener('icegatheringstatechange', onIceState);
      signal.removeEventListener('abort', onAbort);
    };
    const finish = () => {
      cleanup();
      resolve();
    };
    const onIceState = () => { if (peer.iceGatheringState === 'complete') finish(); };
    const onAbort = () => {
      cleanup();
      reject(new DOMException('Cancelled', 'AbortError'));
    };
    const timer = window.setTimeout(finish, 3500);
    peer.addEventListener('icegatheringstatechange', onIceState);
    signal.addEventListener('abort', onAbort, { once: true });
    if (signal.aborted) onAbort();
  });
}

interface PeerSession {
  peer: RTCPeerConnection;
  controller: AbortController;
  endpoint: string | null;
}

export function useWebRtc(video: RefObject<HTMLVideoElement | null>, enabled: boolean) {
  const session = useRef<PeerSession | null>(null);
  const [state, setState] = useState<'disconnected' | 'connecting' | 'live'>('disconnected');
  const [error, setError] = useState<string | null>(null);

  const disconnect = useCallback(() => {
    const current = session.current;
    session.current = null;
    if (current) {
      current.controller.abort();
      current.peer.close();
      if (current.endpoint) void apiFetch(current.endpoint, { method: 'DELETE' }).catch(() => null);
    }
    if (video.current) video.current.srcObject = null;
    setState('disconnected');
  }, [video]);

  useEffect(() => {
    if (!enabled) disconnect();
    return disconnect;
  }, [enabled, disconnect]);

  const connect = async () => {
    if (session.current) return;
    setError(null);
    setState('connecting');
    try {
      const peer = new RTCPeerConnection();
      const controller = new AbortController();
      const current: PeerSession = { peer, controller, endpoint: null };
      session.current = current;
      const remoteTracks = new MediaStream();
      peer.addTransceiver('video', { direction: 'recvonly' });
      peer.addTransceiver('audio', { direction: 'recvonly' });
      peer.ontrack = (event) => {
        remoteTracks.addTrack(event.track);
        if (video.current) video.current.srcObject = remoteTracks;
      };
      peer.onconnectionstatechange = () => {
        if (session.current !== current) return;
        if (peer.connectionState === 'connected') setState('live');
        if (peer.connectionState === 'failed') {
          setError('WebRTC 连接失败');
          disconnect();
        }
      };
      await peer.setLocalDescription(await peer.createOffer());
      await gatherCandidates(peer, controller.signal);
      const response = await apiFetch('/api/webrtc/whep', {
        method: 'POST', headers: { 'Content-Type': 'application/sdp' },
        body: peer.localDescription?.sdp, signal: controller.signal,
      });
      current.endpoint = response.headers.get('Location');
      if (session.current !== current) {
        if (current.endpoint) await apiFetch(current.endpoint, { method: 'DELETE' });
        return;
      }
      await peer.setRemoteDescription({ type: 'answer', sdp: await response.text() });
    } catch (failure) {
      if (failure instanceof DOMException && failure.name === 'AbortError') return;
      disconnect();
      setError(describeError(failure));
    }
  };

  return { state, error, connect, disconnect };
}

const keyNames: Record<string, string> = {
  Escape: 'Esc', Tab: 'Tab', CapsLock: 'Caps', ShiftLeft: 'Shift', ControlLeft: 'Ctrl',
  AltLeft: 'Alt', ShiftRight: 'RShift', ControlRight: 'RCtrl', AltRight: 'RAlt', Space: 'Space',
  Enter: 'Enter', Backspace: 'Backspace', Insert: 'Insert', Delete: 'Delete', Home: 'Home', End: 'End',
  PageUp: 'PageUp', PageDown: 'PageDown', ArrowUp: 'Up', ArrowDown: 'Down', ArrowLeft: 'Left',
  ArrowRight: 'Right', PrintScreen: 'PrintScreen', Semicolon: ';', Equal: '=', Comma: ',', Minus: '-',
  Period: '.', Slash: '/', Backquote: '`', BracketLeft: '[', Backslash: '\\', BracketRight: ']', Quote: "'",
};
const digits = ['Zero', 'One', 'Two', 'Three', 'Four', 'Five', 'Six', 'Seven', 'Eight', 'Nine'];
const buttons = ['LB', 'MB', 'RB'];

function physicalKey(code: string): string | undefined {
  if (/^Key[A-Z]$/.test(code)) return code.slice(3);
  if (/^Digit[0-9]$/.test(code)) return digits[Number(code.at(-1))];
  if (/^F(?:[1-9]|1[0-2])$/.test(code)) return code;
  return keyNames[code];
}

function clamp(value: number, limit: number): number {
  return Math.max(-limit, Math.min(limit, Math.trunc(value)));
}

export function usePointerInput(stage: RefObject<HTMLDivElement | null>, enabled: boolean) {
  const [locked, setLocked] = useState(false);
  const [error, setError] = useState<string | null>(null);
  useEffect(() => {
    if (!enabled) return;
    let lease: AbortController | null = null;
    let sending = false;
    let dx = 0;
    let dy = 0;
    let wheel = 0;
    const pending: Array<{ key: string; pressed: boolean }> = [];

    const ownsPointer = () => document.pointerLockElement === stage.current && stage.current !== null;
    const release = () => {
      lease?.abort();
      lease = null;
      sending = false;
      pending.length = 0;
      dx = dy = wheel = 0;
    };
    const lockChange = () => {
      const active = ownsPointer();
      setLocked(active);
      if (active && !lease) {
        lease = new AbortController();
        setError(null);
      } else if (!active && lease) {
        release();
        void api('/api/control/pause', 'POST').catch((failure: unknown) => setError(describeError(failure)));
      }
    };
    const exit = () => { if (ownsPointer()) document.exitPointerLock(); };
    const queueKey = (key: string, pressed: boolean) => {
      if (pending.length >= 96) {
        setError('输入队列已满，接管已暂停');
        exit();
        return;
      }
      pending.push({ key, pressed });
    };
    const keyboard = (event: KeyboardEvent) => {
      if (!ownsPointer() || event.code === 'Escape') return;
      if (event.code === 'F12' && event.ctrlKey) {
        event.preventDefault();
        if (!event.repeat) void api('/api/emergency-stop', 'POST').catch((failure: unknown) => setError(describeError(failure)));
        exit();
        return;
      }
      const key = physicalKey(event.code);
      if (!key) return;
      event.preventDefault();
      if (!event.repeat) queueKey(key, event.type === 'keydown');
    };
    const mouseButton = (event: MouseEvent) => {
      if (!ownsPointer() || !buttons[event.button]) return;
      event.preventDefault();
      queueKey(buttons[event.button], event.type === 'mousedown');
    };
    const motion = (event: MouseEvent) => {
      if (!ownsPointer()) return;
      dx += event.movementX;
      dy += event.movementY;
    };
    const mouseWheel = (event: WheelEvent) => {
      if (!ownsPointer() || event.deltaY === 0) return;
      event.preventDefault();
      wheel -= Math.sign(event.deltaY) * Math.max(1, Math.round(Math.abs(event.deltaY) / (event.deltaMode === 0 ? 100 : 1)));
    };
    const suppressMenu = (event: MouseEvent) => { if (ownsPointer()) event.preventDefault(); };
    const flush = async () => {
      if (!lease || sending || !ownsPointer() || (!pending.length && !dx && !dy && !wheel)) return;
      const controller = lease;
      const motion = { dx: clamp(dx, 10000), dy: clamp(dy, 10000), wheel: clamp(wheel, 120) };
      dx = dy = wheel = 0;
      const keys = pending.splice(0);
      sending = true;
      try {
        for (const event of keys) await api('/api/input', 'POST', event, controller.signal);
        if (motion.dx || motion.dy || motion.wheel) await api('/api/input', 'POST', motion, controller.signal);
      } catch (failure) {
        if (!controller.signal.aborted) {
          setError(describeError(failure));
          exit();
        }
      } finally {
        if (lease === controller) sending = false;
      }
    };

    document.addEventListener('pointerlockchange', lockChange);
    document.addEventListener('keydown', keyboard);
    document.addEventListener('keyup', keyboard);
    document.addEventListener('mousedown', mouseButton);
    document.addEventListener('mouseup', mouseButton);
    document.addEventListener('mousemove', motion);
    document.addEventListener('wheel', mouseWheel, { passive: false });
    document.addEventListener('contextmenu', suppressMenu);
    window.addEventListener('blur', exit);
    const timer = window.setInterval(() => void flush(), 1000 / 30);
    lockChange();
    return () => {
      window.clearInterval(timer);
      document.removeEventListener('pointerlockchange', lockChange);
      document.removeEventListener('keydown', keyboard);
      document.removeEventListener('keyup', keyboard);
      document.removeEventListener('mousedown', mouseButton);
      document.removeEventListener('mouseup', mouseButton);
      document.removeEventListener('mousemove', motion);
      document.removeEventListener('wheel', mouseWheel);
      document.removeEventListener('contextmenu', suppressMenu);
      window.removeEventListener('blur', exit);
      release();
      exit();
      setLocked(false);
    };
  }, [enabled, stage]);

  const lock = async () => {
    const element = stage.current;
    if (!element || !enabled) return;
    try {
      await element.requestPointerLock({ unadjustedMovement: true });
    } catch (failure) {
      if (failure instanceof DOMException && failure.name === 'NotSupportedError') {
        try {
          await element.requestPointerLock();
          return;
        } catch (fallbackFailure) {
          setError(describeError(fallbackFailure));
          return;
        }
      }
      setError(describeError(failure));
    }
  };

  return { locked, error, lock };
}
