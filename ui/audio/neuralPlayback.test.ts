import { describe, expect, it, afterEach, vi } from "vitest";
import { createNeuralPlayback, pcmFrames, Playout, presentation, Delivery } from "./neuralPlayback";
const emitted: Array<{ stop: ReturnType<typeof vi.fn>; onended?: () => void }> = [];
const settings = { voice: "serena", style: "natural", rate: 1 } as const;
class Context {
  currentTime = 0;
  state = "running";
  close = async () => {};
  createBuffer(_ch: number, n: number) {
    return { getChannelData: () => new Float32Array(n), duration: n / 24000 };
  }
  createBufferSource() {
    const node = { start: vi.fn(), stop: vi.fn(), connect: vi.fn(), disconnect: vi.fn() };
    emitted.push(node);
    return node;
  }
}
function body(...packets: number[][]) {
  return new ReadableStream<Uint8Array<ArrayBuffer>>({ start(c) {
    for (const packet of packets) c.enqueue(Uint8Array.from(packet));
    c.close();
  } });
}
async function read(...packets: number[][]) {
  const result: number[] = [];
  for await (const frame of pcmFrames(body(...packets), new AbortController().signal)) result.push(...frame);
  return result;
}
afterEach(() => {
  emitted.length = 0;
  vi.useRealTimers();
  vi.unstubAllGlobals();
});

describe("Dive PCM", () => {
  it("retains split samples and refuses empty or truncated streams", async () => {
    expect(await read([0], [128, 255], [127])).toEqual([-1, 32767 / 32768]);
    await expect(read()).rejects.toThrow();
    await expect(read([0, 1, 2])).rejects.toThrow();
  });
  it("cuts queued sound, the active stream and pending sentence marks together", async () => {
    vi.stubGlobal("AudioContext", Context);
    const report = vi.fn(), chunk = vi.fn(), cancel = vi.fn();
    const stream = new ReadableStream<Uint8Array<ArrayBuffer>>({
      start(c) { c.enqueue(new Uint8Array(4800).fill(1)); c.enqueue(new Uint8Array(4800).fill(1)); }, cancel,
    });
    const render = vi.fn(async (_text: string, _p: unknown, _signal: AbortSignal) => stream);
    const output = createNeuralPlayback(report, chunk, settings, render);
    output.say("One. Two.");
    await vi.waitFor(() => expect(report).toHaveBeenLastCalledWith("talking"));
    output.interrupt();
    expect(emitted).toHaveLength(2);
    expect(emitted.every(n => n.stop.mock.calls.length === 1)).toBe(true);
    expect(render.mock.calls[0][2].aborted).toBe(true);
    expect(cancel).toHaveBeenCalledOnce();
    expect(chunk).toHaveBeenCalledExactlyOnceWith("One.");
    expect(render).toHaveBeenCalledOnce();
    expect(report).toHaveBeenLastCalledWith("ready");
    output.close();
  });
  it("discards a late first packet when replaced before the first sound", async () => {
    vi.stubGlobal("AudioContext", Context);
    const report = vi.fn(), chunk = vi.fn();
    const output = createNeuralPlayback(report, chunk, settings, async () => body([0, 1]));
    output.say("Old.");
    output.say("New.");
    await vi.waitFor(() => expect(chunk).toHaveBeenCalledExactlyOnceWith("New."));
    expect(emitted).toHaveLength(1);
    emitted[0].onended?.();
    expect(report).toHaveBeenLastCalledWith("ready");
    output.close();
  });
  it("bookmarks the audible phrase without merging another turn or marking its cancelled audio", async () => {
    vi.stubGlobal("AudioContext", Context);
    const first = vi.fn(), next = vi.fn();
    const render = vi.fn(async (_text: string) => body([0, 1]));
    const output = createNeuralPlayback(vi.fn(), vi.fn(), settings, render);
    output.append("第一句。", true, 8, first);
    output.append("42。", true, 9, next);
    expect(first).not.toHaveBeenCalled();
    await vi.waitFor(() => expect(first).toHaveBeenCalledOnce());
    expect(render.mock.calls[0][0]).toBe("第一句。");
    output.close();
    // It was scheduled, but the next phrase cannot deliver a bookmark
    // after the player has closed.
    const before = next.mock.calls.length;
    await new Promise(resolve => setTimeout(resolve, 70));
    expect(next).toHaveBeenCalledTimes(before);
  });

  it("keeps short mixed labels in context, preserves a snapshot and never waits for another delta", async () => {
    vi.stubGlobal("AudioContext", Context);
    const preset = { ...settings, rate: 1.2 };
    const render = vi.fn(async (_text: string, _settings: unknown) => body([0, 1]));
    const playback = createNeuralPlayback(vi.fn(), vi.fn(), preset, render);
    playback.append("当前项目。");
    playback.append("48。");
    playback.append("ABC。");
    preset.rate = .85;
    await vi.waitFor(() => expect(render).toHaveBeenCalledOnce());
    expect(render.mock.calls[0].slice(0, 2)).toEqual(["当前项目。 48。 ABC。", { ...settings, rate: 1.2 }]);
    playback.append("下一条。");
    await vi.waitFor(() => expect(render).toHaveBeenCalledTimes(2));
    expect(render.mock.calls[1][1]).toMatchObject({ rate: 1.2 });
    playback.close();
  });

});

describe("PCM playout clock", () => {
  it("places contiguous slices sample-accurately and adapts to observed delivery gaps",()=>{
    const play = new Playout();
    const first = play.schedule(10, .105);
    expect(first.at-10).toBeGreaterThan(0);
    expect(first.at-10).toBeLessThan(.05);
    const next = play.schedule(10.120, .110);
    expect(next.at).toBe(first.until);
    expect(next.gap).toBe(0);
    const gap = play.schedule(next.until + .083, .110);
    expect(gap.gap).toBeCloseTo((gap.at-next.until)*1000);
    expect(gap.gap).toBeGreaterThan(83);
    expect(gap.gap).toBeLessThan(235);
    expect(play.schedule(next.until + .230, .110).gap).toBe(0);
    play.reset();
    const warmer = play.schedule(22,.190);
    expect(warmer.at-22).toBeGreaterThan(first.at-10);
    expect(warmer.gap).toBe(0);
    expect(play.schedule(25,.150).at - 25).toBeLessThan(.025);
  });
  it("uses output timestamps, and falls back to reported output latency on unavailable clocks",()=>{
    vi.useFakeTimers();
    vi.advanceTimersByTime(500);
    const ctx = {currentTime:3,baseLatency:.004, outputLatency:.010};
    expect(presentation(ctx as AudioContext, 3.050)).toBeCloseTo(564);
    const stamp = { getOutputTimestamp: () => ({contextTime:2.977,performanceTime:498}) };
    expect(presentation({...ctx,...stamp} as AudioContext,3.050)).toBeCloseTo(571);
  });
  it("starts at the audible sample, streams before done, and marks an actual underrun and finish only once",async()=>{
    vi.useFakeTimers();
    let context!: Context;
    vi.stubGlobal("AudioContext",class extends Context {
      constructor(){super(); context=this;}
    });
    const mark=vi.fn();
    let feed!:ReadableStreamDefaultController<Uint8Array>;
    const audio=new ReadableStream<Uint8Array>({start(c){feed=c;}});
    const player=createNeuralPlayback(vi.fn(),vi.fn(),settings,async()=>audio,mark);
    player.say("流式。");
    const part=new Uint8Array(4800);
    // 10ms silence, then the first audible sample.
    part[481]=20;
    feed.enqueue(part);
    await vi.advanceTimersByTimeAsync(37);
    expect(mark).toHaveBeenCalledExactlyOnceWith("stream", 0);
    mark.mockClear();
    await vi.advanceTimersByTimeAsync(2);
    expect(mark).toHaveBeenCalledExactlyOnceWith("audio",38);
    emitted[0].onended?.();
    await vi.advanceTimersByTimeAsync(200);
    expect(mark).toHaveBeenCalledOnce();
    context.currentTime=.239;
    feed.enqueue(part);
    feed.close();
    await vi.advanceTimersByTimeAsync(1);
    expect(mark.mock.calls[1][0]).toBe("underrun");
    expect(mark.mock.calls[1][1]).toBeGreaterThan(110);
    emitted[1].onended?.();
    await vi.advanceTimersByTimeAsync(300);
    expect(mark.mock.calls.map(c=>c[0])).toEqual(["audio","underrun","finish"]);
    expect(mark.mock.calls[2][1]).toBeCloseTo(228+mark.mock.calls[1][1]);
    player.close();
  });
  it("does not report cancelling as playback completion or silence as first sound",async()=>{
    vi.useFakeTimers();
    vi.stubGlobal("AudioContext",Context);
    const mark=vi.fn();
    const state=vi.fn();
    const player=createNeuralPlayback(state,vi.fn(),settings,async()=>body([0,0,1,0]),mark);
    player.say("测试");
    await vi.advanceTimersByTimeAsync(90);
    emitted[0].onended?.();
    await vi.advanceTimersByTimeAsync(90);
    expect(state).toHaveBeenLastCalledWith("error");
    expect(mark.mock.calls.every(([k])=>k==="stream")).toBe(true);
    player.say("再试");
    await vi.advanceTimersByTimeAsync(3);
    player.interrupt();
    expect(state).toHaveBeenLastCalledWith("ready");
    expect(mark.mock.calls.every(([k])=>k==="stream")).toBe(true);
    player.close();
  });
});

describe("Adaptive phrase buffering",()=>{
  it("holds a 320 ms block that took 3400 ms until the phrase is complete, then recovers",async()=>{
    vi.useFakeTimers();
    const delivery=new Delivery();
    const c=new AbortController();
    const first=new Uint8Array(15_360).fill(1),second=new Uint8Array(50_880).fill(2);
    let feed!:ReadableStreamDefaultController<Uint8Array>;
    const audio=new ReadableStream<Uint8Array>({start(c){feed=c;}});
    const mark=vi.fn(),delivered:Float32Array[]=[];
    const consume=(async()=>{
      for await (const frame of delivery.phrase(audio,c.signal,0,mark)) delivered.push(frame);
    })();
    await vi.advanceTimersByTimeAsync(3400);
    feed.enqueue(first);
    await vi.advanceTimersByTimeAsync(6700);
    expect(mark).toHaveBeenCalledExactlyOnceWith("buffered",3400);
    expect(delivered).toHaveLength(0);
    feed.enqueue(second);
    feed.close();
    await consume;
    expect(delivered).toHaveLength(1);
    expect(delivered[0].length).toBe((first.length+second.length)/2);
    expect(delivered[0][first.length/2-1]).toBe(257/32768);
    expect(delivered[0][first.length/2]).toBe(514/32768);

    const warm=new ReadableStream<Uint8Array>({start(c){ feed=c; }});
    const playback=delivery.phrase(warm,c.signal,performance.now(),mark);
    const block=playback.next();
    await vi.advanceTimersByTimeAsync(90);
    feed.enqueue(first);
    expect((await block).value).toHaveLength(first.length/2);
    expect(mark).toHaveBeenLastCalledWith("stream",10190);
    feed.close();
    await playback.next();
  });
  it("discards unplayed PCM after barge-in while a slow phrase is buffering",async()=>{
    vi.useFakeTimers();
    const c=new AbortController();
    let feed!:ReadableStreamDefaultController<Uint8Array>;
    const cancel=vi.fn();
    const audio=new ReadableStream<Uint8Array>({start(c){feed=c;},cancel});
    const stream=new Delivery().phrase(audio,c.signal,0);
    const first=stream.next();
    const check=expect(first).rejects.toMatchObject({name:"AbortError"});
    await vi.advanceTimersByTimeAsync(600);
    feed.enqueue(new Uint8Array(4800).fill(1));
    await vi.advanceTimersByTimeAsync(90);
    c.abort();
    await check;
    expect(cancel).toHaveBeenCalledOnce();
  });
  it("starts the next semantic unit before the prior sentence finishes playing",async()=>{
    vi.useFakeTimers();
    vi.stubGlobal("AudioContext",Context);
    const render=vi.fn(async (_:string)=>body([...new Uint8Array(48000).fill(1)]));
    const player=createNeuralPlayback(vi.fn(),vi.fn(),settings,render);
    player.say("第一句。第二句。");
    await vi.advanceTimersByTimeAsync(5);
    expect(render.mock.calls.map(([s])=>s)).toEqual(["第一句。","第二句。"]);
    expect(emitted).toHaveLength(2);
    player.close();
  });
});
