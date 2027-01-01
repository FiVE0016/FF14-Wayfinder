using System.IO.Compression;
using System.Numerics;
using System.Text.Json;

// Shared source. Loaded plugins exchange only BCL counters. No callback,
// game object, custom type or assembly is rooted in the process data slot.
internal sealed record JournalRow(long At,string Owner,string Trip,int Attempt,string Key,
    string Action,string Detail,bool Fault,uint Zone=0,Vector3? Here=null,Vector3? Target=null,string Tape="",
    string Source="")
{
    // Resolved by the reader from independent ticket records, never trusted from disk.
    internal string Caller {get;init;}="";
}

internal static class JourneyJournal
{
    private const string Bus="FF14.LocalToolkit.JourneyJournal.Signal.v1";
    private static readonly object gate=new();
    // Only observed writes to movement axes. Never infer an input from an IPC
    // request, a busy engine, or proximity to a goal. No plugin objects cross contexts.
    private const string MotionBus="FF14.LocalToolkit.Movement.Output.v1";
    private static long[] outputs=new long[5];
    private static int slot=-1;
    private static string idleTrip="";
    private static long idleStart,lastIdle;
    private static long[] signal=new long[4]; // incident time, flush generation, pause, manual mark time
    private static readonly List<JournalRow> page=[];
    private static readonly Queue<JournalRow> recent=[];
    private static string owner="",directory="",trip="",nav="",pageId="",lastText="",lastSource="",tape="";
    private static long lastFrame,lastOrdinary,lastNote,lastTrigger,lastMark,seen,opened,flushed,lastCheck,post;
    private static int attempt;
    private static bool active,dirty,writing,closing,passivePage;
    private static (string Path,JournalRow[] Rows)? waiting;
    private static readonly JsonSerializerOptions Json=new(){IncludeFields=true,MaxDepth=16};
    internal static string? Root {get;private set;}
    internal static string? Error {get;private set;}
    internal static bool Enabled=>Volatile.Read(ref signal[2])==0;
    internal static bool Active=>active;
    internal static long Now=>DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    private static string Id()=>Guid.NewGuid().ToString("N");
    private static string Short(string value,int limit)=>string.IsNullOrEmpty(value)?"":value.Length>limit?value[..limit]:value;

    internal static void Attach(string name,Func<string> getFolder)
    {
        try
        {
            var path=getFolder();
            lock(string.Intern(Bus))
            {
                var app=AppDomain.CurrentDomain;
                if(app.GetData(Bus) is not long[] found || found.Length<4)
                { found=new long[4];app.SetData(Bus,found); }
                signal=found;
                if(app.GetData(MotionBus) is not long[] stamps || stamps.Length!=5)
                { stamps=new long[5];app.SetData(MotionBus,stamps); }
                outputs=stamps;
                slot=name switch { "LocalToolkit"=>0,"Dredgen"=>1,"Wayfinder"=>2,"Sparrow"=>3,_=>-1 };
                if(slot>=0) Interlocked.Exchange(ref outputs[slot],0);
            }
            lock(gate)
            {
                owner=name;
                directory=Path.Combine(path,"Journal");
                Root=Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(path));
                trip=Id();
                closing=false;
                lastTrigger=Volatile.Read(ref signal[0]);
                lastMark=Volatile.Read(ref signal[3]);
                seen=Volatile.Read(ref signal[1]);
            }
        }
        catch { Error="记录目录不可用"; }
    }

    // Size-bounded and non-blocking on the game thread. Paths and event
    // metadata never influence the result of an IPC or gameplay operation.
    internal static void Begin(string action,string detail="")=>Event(1,action,detail,false);
    internal static void Note(string action,string detail="",bool fault=false,string source="")=>
        Event(0,action,detail,fault,source:source);
    internal static void End(string action,string detail="",bool fault=false)=>Event(2,action,detail,fault);
    internal static void Link(ulong ticket,string action)
    {
        if(ticket!=0) Event(3,action,"快雀已受理",false,ticket);
    }
    internal static void Navigation(ulong ticket,string detail)
    {
        if(ticket!=0) Event(4,"发起导航",detail,false,ticket);
    }
    internal static void Tape(string id)
    {
        if(Guid.TryParseExact(id,"N",out _)) Event(5,"路线快照","开始记录实际轨迹",false,0,id);
    }
    internal static long LastIntervention => Volatile.Read(ref outputs[4]);
    internal static void Intervention(long now) => Interlocked.Exchange(ref outputs[4],now);

    internal static void OutputMotion()
    {
        if(slot>=0 && Enabled) Interlocked.Exchange(ref outputs[slot],Environment.TickCount64);
    }

    internal static int RecentOutputs(long now)
    {
        int bits=0;
        for(int i=0;i<4;i++)
        {
            long at=Volatile.Read(ref outputs[i]);
            if(at>0 && now-at is >=0 and <=180) bits|=1<<i;
        }
        return bits;
    }

    internal static void Motion(string action,string detail,bool output=false,string source="",uint zone=0,Vector3? here=null)
    {
        if(!Enabled) return;
        if(output) OutputMotion();
        if(here is {} p && !float.IsFinite(p.LengthSquared())) here=null;
        Event(6,"移动·"+action,detail,false,source:source,zone:zone,here:here);
    }

    private static void Event(int kind,string action,string detail,bool fault,ulong ticket=0,string id="",string source="",
        uint zone=0,Vector3? here=null)
    {
        try
        {
            lock(gate)
            {
                if(closing || directory.Length==0) return;
                long now=Now;
                if(kind is 1 or 4)
                {
                    active=true;trip=Id();attempt=0;nav="";tape="";lastFrame=lastOrdinary=0;
                }
                if(kind==4) nav=ticket.ToString("X16");
                if(kind==5) tape=id;
                if(kind==3) attempt++;
                if(Enabled)
                {
                    var key=kind==3?ticket.ToString("X16"):nav;
                    string label=Short(action,64),desc=Short(detail,220);
                    string input=string.IsNullOrWhiteSpace(source)?owner:Short(source,32);
                    if(kind is 0 or 6 && !fault && now-lastNote<400 && lastSource==input && lastText==label+desc) return;
                    lastText=label+desc;lastSource=input;lastNote=now;
                    if(fault && now-Volatile.Read(ref signal[0])>1000) Interlocked.Exchange(ref signal[0],now);
                    Capture(now);
                    // Idle observations never start or end an actual journey.
                    if(kind==6 && !active)
                    {
                        if(idleTrip.Length==0 || now-lastIdle>10000 || now-idleStart>=45000 || now<lastIdle)
                        { idleTrip=Id();idleStart=now; }
                        lastIdle=now;
                        Add(new(now,owner,idleTrip,0,"",label,desc,false,zone,here,Source:input),true);
                    }
                    else Add(new(now,owner,trip,attempt,key,label,desc,fault,zone,here,Tape:tape,Source:input));
                    if((kind==2 || fault) && now-flushed>=1200) Flush(now);
                }
                if(kind==2)
                {
                    active=false;trip=Id();attempt=0;tape=nav="";lastText="";
                }
            }
        }
        catch { Error="部分事件记录不完整"; }
    }

    internal static void Frame(uint zone,Vector3 position,string state,Vector3? target=null,string source="")
    {
        try
        {
            if(!Enabled || !float.IsFinite(position.LengthSquared()) || zone==0) return;
            long now=Now;
            lock(gate)
            {
                if(closing || directory.Length==0 || now-lastFrame<180) return;
                Capture(now);
                lastFrame=now;
                if(target is {} t && !float.IsFinite(t.LengthSquared())) target=null;
                // A position is an observation. The recorder alone says nothing about the input.
                string input=string.IsNullOrWhiteSpace(source)?"来源未明":Short(source,32);
                var row=new JournalRow(now,owner,trip,attempt,nav,"现场",Short(state,160),false,zone,position,target,tape,input);
                if(now<=post || now-lastOrdinary>=1000)
                {
                    Add(row);
                    lastOrdinary=now;
                }
                else recent.Enqueue(row);
                while(recent.Count>0 && (now-recent.Peek().At>60000 || recent.Count>360)) recent.Dequeue();
            }
        }
        catch { Error="部分现场记录不完整"; }
    }

    internal static void Pause(bool pause)
    {
        Interlocked.Exchange(ref signal[2],pause?1:0);
        if(pause) foreach(ref long stamp in outputs.AsSpan()) Interlocked.Exchange(ref stamp,0);
        RequestFlush();
    }
    internal static void RequestFlush()=>Interlocked.Increment(ref signal[1]);
    internal static void Mark()
    {
        if(!Enabled) return;
        long now=Now;
        Interlocked.Exchange(ref signal[3],now);
        Interlocked.Exchange(ref signal[0],now);
        RequestFlush();
        Pulse(true);
    }

    private static void Capture(long now)
    {
        long stamp=Volatile.Read(ref signal[0]);
        if(stamp!=lastTrigger)
        {
            lastTrigger=stamp;
            post=stamp+15000;
            while(recent.TryDequeue(out var row))
                if(row.At>=stamp-60000) Add(row);
        }
        long marked=Volatile.Read(ref signal[3]);
        if(marked!=lastMark)
        {
            lastMark=marked;
            if(owner=="LocalToolkit" || active)
                Add(new(marked,owner,trip,attempt,nav,"手动标记","保留前 60 秒与后 15 秒的已有现场",true,Tape:tape,Source:"玩家输入"));
        }
    }

    internal static void Pulse(bool force=false)
    {
        try
        {
            long now=Now;
            if(!force && now-lastCheck<100) return;
            lock(gate)
            {
                if(closing || directory.Length==0) return;
                lastCheck=now;
                if(Enabled) Capture(now); else recent.Clear();
                long generation=Volatile.Read(ref signal[1]);
                if(force || generation!=seen || now-flushed>=10000 || post>0 && now>=post)
                {
                    if(now>=post) post=0;
                    seen=generation;
                    Flush(now);
                }
            }
        }
        catch { Error="回放检查点写入失败"; }
    }

    private static void Add(JournalRow row,bool passive=false)
    {
        if(page.Count==0){opened=Now;pageId=Id();passivePage=passive;}
        else if(!passive) passivePage=false;
        page.Add(row);
        dirty=true;
        // Sparse wall/turn observations must not evict older incident pages every 90 s.
        if(page.Count>=1200 || Now-opened>(passivePage?600000:90000)) Flush(Now,true);
    }

    private static void Flush(long now,bool rotate=false)
    {
        if(!dirty) return;
        var job=(Path:Path.Combine(directory,"journey-"+pageId+".jgz"),Rows:page.ToArray());
        if(!writing)
        {
            writing=true;
            _=Task.Run(()=>Write(job));
        }
        else if(waiting==null || waiting.Value.Path==job.Path) waiting=job;
        else
        {
            if(!rotate) return;
            Error="写入繁忙，已略过部分现场";
        }
        if(rotate) page.Clear();
        flushed=now;dirty=false;
    }
    private static void Write((string Path,JournalRow[] Rows) job)
    {
        for(;;)
        {
            string temp=job.Path+".tmp";
            try
            {
                var folder=Path.GetDirectoryName(job.Path)!;
                Directory.CreateDirectory(folder);
                using(var file=new FileStream(temp,FileMode.Create,FileAccess.Write,FileShare.None))
                using(var compressed=new GZipStream(file,CompressionLevel.Fastest))
                    JsonSerializer.Serialize(compressed,job.Rows,Json);
                File.Move(temp,job.Path,true);
                long bytes=0;
                int count=0;
                foreach(var item in Files(folder))
                    if(++count>64 || (bytes+=item.Length)>24*1024*1024) item.Delete();
            }
            catch { Error="本机记录写入失败"; }
            finally { try { if(File.Exists(temp)) File.Delete(temp); } catch {} }
            lock(gate)
            {
                if(waiting is not {} item){writing=false;return;}
                job=item;waiting=null;
            }
        }
    }
    internal static IEnumerable<FileInfo> Files(string folder)=>
        new DirectoryInfo(folder).EnumerateFiles("journey-*.jgz")
            .Where(f=>f.Name.Length==44 && Guid.TryParseExact(f.Name.Substring(8,32),"N",out _) &&
                (f.Attributes&FileAttributes.ReparsePoint)==0)
            .OrderByDescending(f=>f.LastWriteTimeUtc);
    internal static T? Read<T>(FileInfo file,int limit=4*1024*1024)
    {
        using var input=file.Open(FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete);
        if(input.Length is <18 or >2097152) throw new InvalidDataException();
        using var gz=new GZipStream(input,CompressionMode.Decompress);
        using var output=new MemoryStream();
        byte[] buffer=new byte[16384];
        int n;
        while((n=gz.Read(buffer))>0)
        {
            if(output.Length+n>limit) throw new InvalidDataException();
            output.Write(buffer,0,n);
        }
        return JsonSerializer.Deserialize<T>(output.GetBuffer().AsSpan(0,(int)output.Length),Json);
    }

    internal static void Close()
    {
        try
        {
            lock(gate)
            {
                if(closing || directory.Length==0) return;
                if(Enabled && active) End("记录结束","插件卸载");
                Flush(Now,true);
                closing=true;
                recent.Clear();
            }
        }
        catch { Error="回放收尾不完整"; }
    }
}
