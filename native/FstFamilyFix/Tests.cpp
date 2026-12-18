#include "Filter.h"
#include <windows.h>
#include <detours.h>
#include <cstring>
#include <iostream>
#include <stdexcept>
#include <random>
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
}
int main() { try {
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
    std::cout<<passed<<" native checks passed\n"; return 0;
} catch(const std::exception& e) { std::cerr<<"FAIL "<<e.what()<<'\n'; return 1; } }
