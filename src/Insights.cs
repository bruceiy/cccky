using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Web.Script.Serialization;
using System.Security.Cryptography;
using System.Globalization;

namespace CcckyHud
{
    // Only numeric aggregates and model/tool labels are persisted. Never store prompts or tool arguments.
    public class Bucket
    {
        public string day,kind,label;
        public long input,cached,output,calls,failed,known,ms,timed,decoded,ttft,starts;
    }
    public class Ledger
    {
        public long offset,modified,skip=-1,first=-1,last=-1,boundary=-1,ignored;
        public string model="";
        public Dictionary<string,Bucket> rows=new Dictionary<string,Bucket>();
        Bucket Row(string day,string kind,string label)
        {
            if(string.IsNullOrWhiteSpace(label)) label="未标注";
            if(label.Length>120) label=label.Substring(0,120);
            string key=day+"|"+kind+"|"+label;
            Bucket b;
            if(!rows.TryGetValue(key,out b)) rows[key]=b=new Bucket{day=day,kind=kind,label=label};
            return b;
        }
        public void Accept(string line)
        {
            if(line.IndexOf("\"thread_settings_applied\"",StringComparison.Ordinal)<0 &&
               line.IndexOf("\"token_usage_record\"",StringComparison.Ordinal)<0 &&
               line.IndexOf("\"item_completed\"",StringComparison.Ordinal)<0 &&
               line.IndexOf("\"session_meta\"",StringComparison.Ordinal)<0 &&
               line.IndexOf("\"turn_context\"",StringComparison.Ordinal)<0 &&
               line.IndexOf("\"task_started\"",StringComparison.Ordinal)<0 &&
               line.IndexOf("\"skill_invoked\"",StringComparison.Ordinal)<0) return;
            var e=Json.Parse(line);
            if(e==null){ignored++;return;}
            var p=Json.O(e,"payload");
            string type=Json.S(e,"type"), sub=Json.S(p,"type");
            if(type=="session_meta"){
                skip=Math.Max(skip,Json.L(p,"forked_from_ordinal_exclusive",-1));
                if(Json.S(p,"model").Length>0)model=Json.S(p,"model");
                return;
            }
            long ord=Json.L(e,"ordinal",-1);
            if(ord>=0 && ord<=skip) return;
            if(type=="turn_context" || (type=="event_msg" && sub=="thread_settings_applied"))
            {
                var settings=type=="turn_context"?p:(Json.O(p,"thread_settings")??p);
                string next=Json.S(settings,"model");
                if(next.Length==0)next=Json.S(Json.O(Json.O(settings,"collaboration_mode"),"settings"),"model");
                if(next.Length>0)model=next;
                return;
            }
            long ts=Json.TimestampMs(e,"timestamp");
            if(ts<0){ignored++;return;}
            string day=DateTimeOffset.FromUnixTimeMilliseconds(ts).LocalDateTime.ToString("yyyy-MM-dd",CultureInfo.InvariantCulture);
            if(type=="token_usage_record")
            {
                var u=Json.O(p,"usage")??Json.O(p,"turn_token_usage");
                if(u!=null)
                {
                    string name=Json.S(p,"model");
                    if(name.Length>0)model=name;
                    var b=Row(day,"model",model);
                    b.calls++; b.input+=Json.L(u,"input_tokens")+Json.L(u,"cache_write_input_tokens");
                    b.cached+=Json.L(u,"cached_input_tokens"); b.output+=Json.L(u,"output_tokens");
                    if(first>=0 && last>first){b.ms+=last-first;b.decoded+=Json.L(u,"output_tokens");b.timed++;}
                    if(boundary>=0 && first>=boundary && ts>=first){b.ttft+=first-boundary;b.starts++;}
                }
                else ignored++;
                boundary=ts;first=last=-1;return;
            }
            if(type!="event_msg")return;
            if(sub=="task_started")
            {
                long start=Json.L(p,"started_at",-1);
                boundary=start>0?start*1000:ts;first=last=-1;return;
            }
            if(sub=="skill_invoked"){Row(day,"skill",Json.S(p,"name")).calls++;return;}
            if(sub!="item_completed")return;
            var item=Json.O(p,"item");
            string k=Json.S(item,"type");
            long a=Json.L(p,"started_at_ms",-1),z=Json.L(p,"completed_at_ms",-1);
            if(Metrics.OutputItems.Contains(k))
            {
                if(first<0) first=a>=0?a:z;
                if(z>=0)last=z;
                return;
            }
            if(k=="ContextCompaction"){first=last=-1;if(z>=0)boundary=z;return;}
            if(!Metrics.ToolItems.Contains(k) && k!="ImageGeneration" && k!="SkillInvocation")return;
            if(z>=0)boundary=z;
            string label=k;
            if(k=="McpToolCall")label="MCP / "+Json.S(item,"server")+" / "+Json.S(item,"tool");
            if(k=="SkillInvocation")label=Json.S(item,"name");
            var r=Row(day,k=="SkillInvocation"?"skill":"tool",label);
            r.calls++;
            if(a>=0 && z>=a){r.ms+=z-a;r.timed++;}
            string status=Json.S(item,"status").ToLowerInvariant();
            bool fail=status=="failed"||status=="error"||Json.L(item,"exit_code",0)!=0;
            if(fail)r.failed++;
            if(fail||status=="completed"||status=="success"||Json.Raw(item,"exit_code")!=null) r.known++;
        }
        public void Append(string path)
        {
            using(var f=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete))
            using(var line=new MemoryStream())
            {
                f.Position=offset;
                byte[] buf=new byte[65536]; int n;
                while((n=f.Read(buf,0,buf.Length))>0)
                {
                    int begin=0;
                    for(int i=0;i<n;i++)if(buf[i]==10)
                    {
                        line.Write(buf,begin,i-begin);
                        Accept(Encoding.UTF8.GetString(line.GetBuffer(),0,(int)line.Length));
                        line.SetLength(0);begin=i+1;offset=f.Position-n+begin;
                    }
                    line.Write(buf,begin,n-begin);
                }
            }
        }
    }

    sealed class SummaryDb : IDisposable
    {
        IntPtr db;
        const string Dll="winsqlite3.dll";
        [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)] static extern int sqlite3_open_v2(byte[] path,out IntPtr db,int flags,IntPtr vfs);
        [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)] static extern int sqlite3_close(IntPtr db);
        [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)] static extern int sqlite3_prepare_v2(IntPtr db,byte[] sql,int n,out IntPtr stmt,IntPtr tail);
        [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)] static extern int sqlite3_step(IntPtr stmt);
        [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)] static extern int sqlite3_finalize(IntPtr stmt);
        [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)] static extern IntPtr sqlite3_column_text(IntPtr stmt,int col);
        [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)] static extern int sqlite3_column_bytes(IntPtr stmt,int col);
        static byte[] Bytes(string t){return Encoding.UTF8.GetBytes(t+"\0");}
        public SummaryDb()
        {
            var dir=Path.GetDirectoryName(Log.Path);
            Directory.CreateDirectory(dir);
            if(sqlite3_open_v2(Bytes(Path.Combine(dir,"analytics-v3.sqlite")),out db,6,IntPtr.Zero)!=0){Dispose();throw new IOException();}
            try{Run("CREATE TABLE IF NOT EXISTS totals(id TEXT PRIMARY KEY, data TEXT)");}
            catch{Dispose();throw;}
        }
        public string Run(string sql)
        {
            IntPtr st=IntPtr.Zero;
            try
            {
                if(sqlite3_prepare_v2(db,Bytes(sql),-1,out st,IntPtr.Zero)!=0)throw new IOException();
                int rc=sqlite3_step(st);
                if(rc==101)return null;
                if(rc!=100)throw new IOException();
                IntPtr p=sqlite3_column_text(st,0);
                byte[] b=new byte[sqlite3_column_bytes(st,0)];
                if(b.Length>0) Marshal.Copy(p,b,0,b.Length);
                return Encoding.UTF8.GetString(b);
            }
            finally{if(st!=IntPtr.Zero)sqlite3_finalize(st);}
        }
        public void Dispose(){if(db!=IntPtr.Zero){sqlite3_close(db);db=IntPtr.Zero;}}
    }
    public static class Insights
    {
        static readonly object gate=new object();
        static readonly JavaScriptSerializer codec=new JavaScriptSerializer{MaxJsonLength=Int32.MaxValue};
        static readonly Dictionary<string,Ledger> memory=new Dictionary<string,Ledger>();
        public static string Html()
        {
            using(var s=typeof(Insights).Assembly.GetManifestResourceStream("InsightsHtml"))
            using(var sr=new StreamReader(s))return sr.ReadToEnd();
        }
        public static string Read()
        {
            lock(gate)
            {
                SummaryDb db=null;
                try{db=new SummaryDb();}catch{}
                int errors=0,scanned=0;
                long skipped=0;
                var result=new List<object>();
                using(var sha=SHA256.Create())
                try
                {
                    foreach(var file in Sessions.List())
                    {
                        string key=BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes("model2|"+TimeZoneInfo.Local.Id+"|"+file.Path))).Replace("-","");
                        Ledger log;
                        try
                        {
                            if(!memory.TryGetValue(key,out log) && db!=null)
                            {
                                try{
                                    string prev=db.Run("SELECT data FROM totals WHERE id='"+key+"'");
                                    if(prev!=null)log=codec.Deserialize<Ledger>(prev);
                                }catch{log=null;}
                            }
                            if(log==null || (log.ignored>0 && !memory.ContainsKey(key)) || file.Size<log.offset || (file.Size==log.offset && file.MtimeMs!=log.modified))log=new Ledger();
                            if(file.Size>log.offset)
                            {
                                log.Append(file.Path);log.modified=file.MtimeMs;scanned++;
                                if(db!=null)try{
                                    string data=codec.Serialize(log).Replace("'","''");
                                    db.Run("INSERT OR REPLACE INTO totals VALUES('"+key+"','"+data+"')");
                                }catch{db.Dispose();db=null;}
                            }
                            memory[key]=log;skipped+=log.ignored;
                            result.Add(new {id=key.Substring(0,16),rows=log.rows.Values});
                        }
                        catch{memory.Remove(key);errors++;}
                    }
                    return codec.Serialize(new {files=result,errors=errors,skipped=skipped,scanned=scanned,persistent=db!=null,today=DateTime.Today.ToString("yyyy-MM-dd",CultureInfo.InvariantCulture)});
                }
                finally{if(db!=null)db.Dispose();}
            }
        }
    }
}
