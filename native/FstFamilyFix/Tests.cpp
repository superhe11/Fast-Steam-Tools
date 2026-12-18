#include "Filter.h"
#include "HookGuard.h"
#include <windows.h>
#include <detours.h>
#include <cstring>
#include <iostream>
#include <stdexcept>
#include <random>
#include <memory>
using namespace FamilyFix;
namespace {
int passed = 0;
void Check(bool ok, const char* text) { if (!ok) throw std::runtime_error(text); ++passed; std::cout << "PASS " << text << '\n'; }
void Var(Bytes& b, uint64_t n) { do { auto v = uint8_t(n & 127); n >>= 7; b.push_back(v | (n ? 128 : 0)); } while(n); }
Bytes Cat(Bytes a, const Bytes& b) { a.insert(a.end(),b.begin(),b.end()); return a; }
Bytes V(unsigned id,uint64_t n) { Bytes b; Var(b,id*8); Var(b,n); return b; }
Bytes F(unsigned id,uint64_t n) { Bytes b; Var(b,id*8+1); for(int i=0;i<8;i++) b.push_back(uint8_t(n>>(8*i))); return b; }
Bytes L(unsigned id,Bytes data) { Bytes b; Var(b,id*8+2); Var(b,data.size()); return Cat(b,data); }
Bytes Text(unsigned id,const char* text) { return L(id,Bytes(text,text+std::strlen(text))); }
Bytes Frame(unsigned msg,Bytes body={},Bytes header={}) { Bytes b; uint32_t v=msg|0x80000000u, size=uint32_t(header.size()); b.resize(8); std::memcpy(b.data(),&v,4); std::memcpy(b.data()+4,&size,4); return Cat(Cat(b,header),body); }
bool Same(const Bytes& b,Direction d,const Targets& t) { auto r=Filter(b,d,t); return !r.changed && !r.suppress && r.bytes.empty(); }
Bytes Game(uint64_t id) { return L(1,Cat(F(2,id),V(9,77))); }
Bytes Stop(unsigned id) { return L(2,Cat(V(1,id),V(2,1234))); }
Bytes Lock(unsigned id,bool locked=true) { return L(2,Cat(Cat(V(1,id),V(2,locked)),Cat(L(3,V(1,1234)),V(99,123)))); }
__declspec(noinline) int Target(int x) { volatile int v=x; return v+7; }
using Fn=int(*)(int);
Fn bst=nullptr, family=nullptr;
int bCalls=0,fCalls=0;
int Bst(int x) { ++bCalls; return bst(x); }
int Family(int x) { ++fCalls; return family(x); }
void Attach(Fn& original,Fn hook) {
    Check(DetourTransactionBegin()==0,"hook transaction starts");
    Check(DetourUpdateThread(GetCurrentThread())==0,"hook thread enrolled");
    Check(DetourAttach(reinterpret_cast<PVOID*>(&original),reinterpret_cast<PVOID>(hook))==0,"hook attaches");
    Check(DetourTransactionCommit()==0,"hook transaction commits");
}
void Detach(Fn& original,Fn hook) {
    DetourTransactionBegin(); DetourUpdateThread(GetCurrentThread());
    Check(DetourDetach(reinterpret_cast<PVOID*>(&original),reinterpret_cast<PVOID>(hook))==0,"hook detaches");
    Check(DetourTransactionCommit()==0,"hook detach commits");
}
struct HeapFixture {
    HANDLE start, ready, release;
    bool locked = false;
};
DWORD WINAPI HoldHeap(void* argument) {
    auto& fixture = *static_cast<HeapFixture*>(argument);
    if (WaitForSingleObject(fixture.start,5000) != WAIT_OBJECT_0) return 1;
    fixture.locked = HeapLock(GetProcessHeap()) != FALSE;
    SetEvent(fixture.ready);
    const DWORD released = WaitForSingleObject(fixture.release,10000);
    if (fixture.locked) HeapUnlock(GetProcessHeap());
    return released == WAIT_OBJECT_0 ? 0 : 1;
}
DWORD WINAPI WaitForRelease(void* argument) {
    return WaitForSingleObject(static_cast<HANDLE>(argument),10000) == WAIT_OBJECT_0 ? 0 : 1;
}
void CheckTransactionWithLockedHeap(bool commit) {
    using Handle = std::unique_ptr<void,decltype(&CloseHandle)>;
    Handle start(CreateEventW(nullptr,TRUE,FALSE,nullptr),CloseHandle);
    Handle ready(CreateEventW(nullptr,TRUE,FALSE,nullptr),CloseHandle);
    Handle release(CreateEventW(nullptr,TRUE,FALSE,nullptr),CloseHandle);
    Check(start && ready && release,"test synchronization events created");
    HeapFixture fixture{start.get(),ready.get(),release.get()};
    Handle holder(CreateThread(nullptr,0,HoldHeap,&fixture,0,nullptr),CloseHandle);
    Handle another(CreateThread(nullptr,0,WaitForRelease,release.get(),0,nullptr),CloseHandle);
    auto finishThreads = [&] {
        SetEvent(start.get());
        SetEvent(release.get());
        bool resumed = true;
        for (auto handle : {holder.get(),another.get()}) {
            if (!handle) continue;
            if (WaitForSingleObject(handle,2000)!=WAIT_OBJECT_0) {
                resumed = false;
                ResumeThread(handle); // Test-owned threads only, for cleanup on failure.
                if (WaitForSingleObject(handle,5000)!=WAIT_OBJECT_0) TerminateProcess(GetCurrentProcess(),1);
            }
            DWORD code = 1;
            if (!GetExitCodeThread(handle,&code) || code!=0) resumed = false;
        }
        return resumed;
    };
    if (!holder || !another) {
        finishThreads();
        Check(false,"test threads created");
    }
    family=Target; fCalls=0;
    const LONG begin = DetourTransactionBegin();
    const LONG attach = begin == NO_ERROR ? DetourAttach(reinterpret_cast<PVOID*>(&family),reinterpret_cast<PVOID>(Family)) : begin;
    if (attach != NO_ERROR) {
        DetourTransactionAbort();
        finishThreads();
        Check(false,"heap-lock transaction prepares trampoline");
    }
    SetEvent(start.get());
    // No CRT allocation or logging until the suspended heap owner is resumed.
    // The test runner has a hard timeout in case a regression deadlocks here.
    const bool locked = WaitForSingleObject(ready.get(),5000)==WAIT_OBJECT_0 && fixture.locked;
    LONG first = ERROR_INVALID_OPERATION, second = ERROR_INVALID_OPERATION;
    LONG failure = NO_ERROR;
    if (locked) {
        first = DetourUpdateThread(holder.get());
        if (first == NO_ERROR) second = DetourUpdateThread(another.get());
        if (!commit && second == NO_ERROR) failure = DetourUpdateThread(nullptr);
    }
    const LONG result = commit && first == NO_ERROR && second == NO_ERROR ? DetourTransactionCommit() : DetourTransactionAbort();
    const bool bothResumed = finishThreads();
    Check(locked && first==NO_ERROR && second==NO_ERROR,"Detours enrolls both threads without allocating from the locked process heap");
    Check(commit || failure!=NO_ERROR,"transaction failure is detected after both threads are suspended");
    Check(result==NO_ERROR && bothResumed,"transaction finishes and resumes both suspended threads");
    volatile Fn call=Target;
    Check(call(10)==17 && fCalls==(commit ? 1 : 0),"transaction commit installs or abort restores the original function");
    if (commit) Detach(family,Family);
}
void CheckIndependentTransaction(const wchar_t* dllPath) {
    auto library = LoadLibraryW(dllPath);
    Check(library != nullptr,"second independent Detours library loads");
    auto prepare = reinterpret_cast<LONG(*)(void*)>(GetProcAddress(library,"PrepareIndependentHook"));
    auto commit = reinterpret_cast<LONG(*)()>(GetProcAddress(library,"CommitIndependentHook"));
    auto remove = reinterpret_cast<LONG(*)()>(GetProcAddress(library,"RemoveIndependentHook"));
    auto calls = reinterpret_cast<int(*)()>(GetProcAddress(library,"IndependentCalls"));
    Check(prepare && commit && remove && calls,"independent transaction exports available");
    auto entry = reinterpret_cast<uint8_t*>(Target);
    HookEntry guard;
    guard.entry = entry;
    family = Target;
    auto pointer = reinterpret_cast<PVOID*>(&family);
    Check(!guard.observed.Read(entry,64).empty(),"snapshot records the original hook entry");
    using Handle = std::unique_ptr<void,decltype(&CloseHandle)>;
    Handle release(CreateEventW(nullptr,TRUE,FALSE,nullptr),CloseHandle);
    Check(release != nullptr,"race-test synchronization event created");
    Handle suspended(CreateThread(nullptr,0,WaitForRelease,release.get(),0,nullptr),CloseHandle);
    Check(suspended != nullptr,"race-test thread created");
    Check(DetourTransactionBegin()==NO_ERROR && guard.Prepare(pointer,reinterpret_cast<PVOID>(Family)),"FST prepares its transaction against the original entry");
    Check(prepare(entry)==NO_ERROR && commit()==NO_ERROR,"another Detours instance commits while FST is prepared");
    const LONG enrolled = DetourUpdateThread(suspended.get());
    const bool ready = guard.Ready(pointer);
    const LONG aborted = DetourTransactionAbort();
    SetEvent(release.get());
    const bool resumed = WaitForSingleObject(suspended.get(),5000)==WAIT_OBJECT_0;
    Check(enrolled==NO_ERROR && !ready,"precommit guard rejects changed entry bytes after suspension");
    Check(aborted==NO_ERROR && resumed,"FST aborts its stale transaction and resumes the thread");
    volatile Fn call = Target;
    Check(call(10)==17 && calls()==1,"aborting preserves the independent hook");
    Check(remove()==NO_ERROR,"independent hook removed before testing the reverse order");

    // The other library can also prepare first and commit later. Its code is not
    // ours to change. In that case the stored installed-chain snapshot must fail.
    Check(prepare(entry)==NO_ERROR,"independent library prepares its own transaction first");
    guard = HookEntry{};
    guard.entry = entry;
    family = Target;
    Check(!guard.observed.Read(entry,64).empty(),"FST records the entry before preparing");
    Check(DetourTransactionBegin()==NO_ERROR && guard.Prepare(pointer,reinterpret_cast<PVOID>(Family)) && guard.Ready(pointer),"FST validates its prepared transaction");
    Check(DetourTransactionCommit()==NO_ERROR,"FST commits before the independent library");
    HookSnapshot installed;
    Check(guard.RecordInstalled(installed) && installed.Unchanged(),"FST records its committed hook chain");
    Check(commit()==NO_ERROR && !installed.Unchanged(),"late independent commit is detected by installed-chain validation");
    Check(call(10)==17 && calls()==1,"the independent hook remains callable after the late commit");
    Check(remove()==NO_ERROR,"independent late hook removed");
    FreeLibrary(library);
}
}
int wmain(int argc,wchar_t** argv) { try {
    Targets targets{601220,4348910};
    for(unsigned msg : {742u,5410u}) {
        auto other=Cat(Game(440),Cat(Game(480),Game(uint64_t(601220)|(1ull<<32))));
        auto unknown=V(85,999);
        auto input=Frame(msg,Cat(Cat(Game(601220),other),unknown),V(1,123));
        auto r=Filter(input,Direction::Send,targets);
        Check(r.changed && !r.suppress && r.bytes==Frame(msg,Cat(other,unknown),V(1,123)),"games: only selected plain AppIDs removed, header/unknown preserved");
        Check(Same(r.bytes,Direction::Send,targets),"games: idempotent");
        Check(Filter(Frame(msg,Game(601220)),Direction::Send,targets).bytes==Frame(msg),"games: empty report retained");
        Check(Same(Frame(msg),Direction::Send,targets),"games: empty clear-presence report forwarded");
        Check(Same(input,Direction::Receive,targets),"games: receive direction untouched");
        Check(Same(input,Direction::Send,{}),"disabled scope leaves bytes untouched");
    }
    Check(Filter(Frame(7501,V(1,5),V(3,601220)),Direction::Send,targets).suppress,"rich presence: selected routing AppID suppressed");
    Check(Same(Frame(7501,V(1,601220)),Direction::Send,targets),"rich presence: unscoped report forwarded");
    Check(Same(Frame(7501,{},V(3,440)),Direction::Send,targets),"rich presence: other game forwarded");
    auto notify=Text(12,"FamilyGroupsClient.NotifyRunningApps#1");
    for(unsigned msg : {146u,147u}) {
        auto r=Filter(Frame(msg,Cat(Lock(601220),Lock(440)),notify),Direction::Receive,targets);
        auto expected=L(2,Cat(V(1,601220),V(99,123)));
        Check(r.changed && r.bytes==Frame(msg,Cat(expected,Lock(440)),notify),"family locks: only selected lock and members cleared");
        Check(Same(r.bytes,Direction::Receive,targets),"family locks: idempotent");
        Check(Same(Frame(msg,Lock(601220),Text(12,"Other#1")),Direction::Receive,targets),"other unified messages untouched");
    }
    auto unknown=V(98,7);
    auto r=Filter(Frame(9406,Cat(Cat(V(1,120),Stop(601220)),unknown)),Direction::Receive,targets);
    Check(r.changed && r.bytes==Frame(9406,unknown),"stop: selected apps and their timer removed");
    r=Filter(Frame(9406,Cat(Cat(V(1,120),Stop(601220)),Stop(440))),Direction::Receive,targets);
    Check(r.changed && r.bytes==Frame(9406,Cat(V(1,120),Stop(440))),"stop: unrelated app and timer preserved");
    Check(Same(Frame(9406,V(1,120)),Direction::Receive,targets),"stop: global/unscoped stop never hidden");
    Check(Same(Frame(757,V(1,5)),Direction::Receive,targets),"logged-off always forwarded");
    Check(Same(Frame(742,L(1,Bytes{0x80})),Direction::Send,targets),"malformed nested protobuf passed through");
    auto truncated=Frame(742,Game(601220)); truncated[4]=255;
    Check(Same(truncated,Direction::Send,targets),"truncated header passed through");
    Check(Same(Frame(742,Bytes{0x0b,0x0c}),Direction::Send,targets),"unsupported group wire type passed through");
    Check(Same(Frame(742,Cat(Game(601220),Bytes{0x80})),Direction::Send,targets),"malformed suffix prevents partial rewrite");
    std::mt19937 random(17);
    for(int i=0;i<10000;++i) {
        Bytes b(random()%512); for(auto& n:b) n=uint8_t(random());
        if(i%2==0) b=Frame(i%4==0?742:9406,b);
        auto q=Filter(b,i%4==0?Direction::Send:Direction::Receive,targets);
        if(q.changed && (!ValidFrame(q.bytes) || q.bytes.size()>b.size())) throw std::runtime_error("invalid fuzz rewrite");
    }
    Check(true,"10,000 malformed/random packets do not crash or grow");
    for(bool bstFirst : {true,false}) {
        bst=Target; family=Target; bCalls=fCalls=0;
        if(bstFirst) { Attach(bst,Bst); Attach(family,Family); }
        else { Attach(family,Family); Attach(bst,Bst); }
        volatile Fn call=Target;
        Check(call(10)==17 && bCalls==1 && fCalls==1,"two independent hooks chain once in either installation order");
        if(bstFirst) { Detach(family,Family); Detach(bst,Bst); }
        else { Detach(bst,Bst); Detach(family,Family); }
        Check(call(10)==17,"original restored after chained hooks removed");
    }
    CheckTransactionWithLockedHeap(true);
    CheckTransactionWithLockedHeap(false);
    if (argc != 2) throw std::runtime_error("Missing independent Detours test library");
    CheckIndependentTransaction(argv[1]);
    std::cout<<passed<<" native checks passed\n"; return 0;
} catch(const std::exception& e) { std::cerr<<"FAIL "<<e.what()<<'\n'; return 1; } }
