import { afterEach, describe, expect, it, vi } from "vitest";
import { call, receivePacket, synthesize, retireVoice } from "./native";
import { Delivery } from "./neuralPlayback";

const preset = {voice:"serena",style:"natural",rate:1.2} as const;
function bridge() {
  const invoke = vi.fn(async (_:string, _msg:any):Promise<any> => {});
  vi.stubGlobal("window",{__TAURI__:{core:{invoke}}});
  return invoke;
}
afterEach(()=>{vi.unstubAllGlobals();vi.useRealTimers();});

describe("Rust synthesis bridge",()=>{
  it("plays even a small first TLS packet immediately, guarding later slow phrases",async()=>{
    vi.useFakeTimers();
    const invoke=bridge(), delivery=new Delivery(), c=new AbortController(), mark=vi.fn();
    const stream=await synthesize("测试。",preset,c.signal);
    const [id]=invoke.mock.calls[0][1].args;
    const playback=delivery.phrase(stream,c.signal,0,mark);
    const first=playback.next();
    await vi.advanceTimersByTimeAsync(1400);
    receivePacket({id,backend:"api",pcm:btoa("a".repeat(4800))});
    expect((await first).value).toHaveLength(2400);
    expect(mark).toHaveBeenCalledExactlyOnceWith("stream",1400);
    const next=playback.next();
    await vi.advanceTimersByTimeAsync(500);
    receivePacket({id,backend:"api",pcm:"AwQ=",done:true});
    expect((await next).value).toHaveLength(1);
    await playback.next();
    const follow=await synthesize("下一句。",preset,c.signal);
    const [secondId]=invoke.mock.calls[1][1].args;
    const second=delivery.phrase(follow,c.signal,performance.now(),mark);
    const frame=second.next();
    await vi.advanceTimersByTimeAsync(800);
    receivePacket({id:secondId,backend:"api",pcm:"AQI="});
    await vi.advanceTimersByTimeAsync(100);
    expect(mark).toHaveBeenLastCalledWith("buffered",2700);
    receivePacket({id:secondId,backend:"api",pcm:"AwQ=",done:true});
    expect((await frame).value).toHaveLength(2);
    await second.next();
  });
  it("keeps the selected preset and streams every packet before completion",async()=>{
    const invoke=bridge();
    const samples=await synthesize("测试。",preset,new AbortController().signal);
    expect(invoke).toHaveBeenCalledExactlyOnceWith("bridge", {method:"LocalSpeak",args:[expect.any(String),{...preset,text:"测试。"}]});
    const [id]=invoke.mock.calls[0][1].args;
    const reader=samples.getReader();
    receivePacket({id:"previous",pcm:"AQI=",done:true});
    receivePacket({id,pcm:"AwQ="});
    expect((await reader.read()).value).toEqual(Uint8Array.from([3,4]));
    receivePacket({id,pcm:"BQY="});
    expect((await reader.read()).value).toEqual(Uint8Array.from([5,6]));
    receivePacket({id,done:true});
    expect((await reader.read()).done).toBe(true);
    expect(invoke).toHaveBeenCalledTimes(1);
  });
  it("discards a partially rendered sentence and cannot replay a late completion",async()=>{
    const invoke=bridge(), c=new AbortController();
    const stream=await synthesize("打断。",preset,c.signal);
    const [id]=invoke.mock.calls[0][1].args;
    receivePacket({id,pcm:"AAE="});
    c.abort();
    receivePacket({id,done:true});
    expect(invoke).toHaveBeenLastCalledWith("bridge",{method:"LocalCancelSpeech",args:[id]});
    await expect(stream.getReader().read()).rejects.toMatchObject({name:"AbortError"});
    expect(invoke).toHaveBeenCalledTimes(2);
  });
  it("does not switch to system playback if no voice model is installed",async()=>{
    const invoke=bridge(), speak=vi.fn();
    vi.stubGlobal("speechSynthesis",{speak});
    invoke.mockRejectedValueOnce(new Error("missing"));
    const stream=await synthesize("试音",preset,new AbortController().signal);
    await expect(stream.getReader().read()).rejects.toThrow("speech-renderer");
    expect(speak).not.toHaveBeenCalled();
  });
  it("keeps a standby, a failed command, and a wake ordered while a submit is in flight",async()=>{
    const invoke=bridge();
    let dispatch!:()=>void;
    invoke.mockReturnValueOnce(new Promise(resolve=>{dispatch=()=>resolve(null)})).mockResolvedValueOnce(null).mockRejectedValueOnce("unavailable");
    const a=call("LocalSubmit","执行"),b=call("LocalControl","standby"),c=call("LocalControl","stop"),d=call("LocalControl","wake");
    await Promise.resolve();
    expect(invoke).toHaveBeenCalledTimes(1);
    dispatch();
    await Promise.allSettled([a,b,c,d]);
    expect(invoke.mock.calls.map(([,q])=>q.args[0])).toEqual(["执行","standby","stop","wake"]);
  });
});

it("cancels a muted TTS request by its id after pending registration and suppresses late packets", async () => {
  const invoke = bridge(), c = new AbortController();
  let accept!: () => void;
  invoke.mockReturnValueOnce(new Promise(resolve => { accept = () => resolve(null); }));
  const stream = await synthesize("播报", preset, c.signal);
  const [id] = invoke.mock.calls[0][1].args;
  c.abort();
  receivePacket({id,pcm:"AAE="});
  expect(invoke).toHaveBeenCalledTimes(1);
  accept();
  await expect(stream.getReader().read()).rejects.toMatchObject({name:"AbortError"});
  expect(invoke).toHaveBeenLastCalledWith("bridge", {method:"LocalCancelSpeech", args:[id]});
});

it("drops undispatched speech superseded by stop without discarding the new keyboard task", async () => {
  const invoke = bridge();
  let finish!: () => void;
  invoke.mockReturnValueOnce(new Promise(resolve => { finish = () => resolve(null); }));
  const before = call("LocalSubmit", "已发出", "voice");
  await Promise.resolve();
  const late = call("LocalSubmit", "继续", "voice");
  retireVoice();
  const stop = call("LocalControl", "stop");
  const typed = call("LocalSubmit", "新任务");
  finish();
  await Promise.all([before,late,stop,typed]);
  expect(invoke.mock.calls.map(([,q]) => q.args[0])).toEqual(["已发出","stop","新任务"]);
});
