// Decodificador NT8 .ncd (tick Last), formato según jrstokka/NinjaTraderNCDFiles (MIT).
// Uso: NcdTicks <carpeta db/tick/INSTR> <desde yyyyMMdd> <hasta yyyyMMdd> <salida.csv>
// Vuelca "yyyy-MM-dd HH:mm:ss.fff,precio". La hora es la de NT8 (Nueva York): verificado contra los precios de los registros.
using System.Globalization;
static class P {
  static ushort U16(byte[] b, ref int i){ ushort v=(ushort)(b[i]<<8|b[i+1]); i+=2; return v; }
  static uint U32(byte[] b, ref int i){ uint v=(uint)(b[i]<<24|b[i+1]<<16|b[i+2]<<8|b[i+3]); i+=4; return v; }
  static ulong U64(byte[] b, ref int i){ ulong v=0; for(int k=0;k<8;k++) v=v<<8|b[i+k]; i+=8; return v; }
  static IEnumerable<(long t,double p)> Ticks(string path){
    var b=File.ReadAllBytes(path); if(b.Length<28) yield break;
    double ts=BitConverter.ToDouble(b,4), last=BitConverter.ToDouble(b,12); long t=(long)BitConverter.ToUInt64(b,20);
    int i=28;
    while(i<b.Length){
      int m1=b[i], m2=b[i+1]; i+=2;
      int tb=m1&7;
      if(tb==5) t+=(long)b[i++]*10_000_000; else if(tb==4) t+=(long)U64(b,ref i); else if(tb==3) t+=U32(b,ref i); else if(tb==2) t+=U16(b,ref i); else if(tb==1) t+=b[i++];
      int pb=m1&0xC0; long pd=0;
      if(pb==0xC0) pd=(long)U32(b,ref i)-0x80000000L; else if(pb==0x80) pd=b[i++]-128; else if(pb==0x40) pd=(m2&0x1F)-16;
      last=Math.Round(last+pd*ts,2);
      int sp=m1&0x38; if(sp==0x38) i+=2; else if(sp==0x30) i+=1;
      int vb=m2&0xE0;
      if(vb==0xE0) i+=8; else if(vb==0xC0) i+=4; else if(vb==0xA0) i+=2; else if(vb==0x80||vb==0x60||vb==0x20||vb==0x40) i+=1;
      yield return (t,last);
    }
  }
  static void Main(string[] a){
    // a[0]=carpeta ticks, a[1]=desde yyyyMMdd, a[2]=hasta, a[3]=salida
    var files=Directory.GetFiles(a[0],"*.Last.ncd").Where(f=>{var n=Path.GetFileName(f)[..8]; return string.Compare(n,a[1])>=0 && string.Compare(n,a[2])<=0;}).OrderBy(f=>f).ToList();
    using var w=new StreamWriter(a[3]); long n=0;
    foreach(var f in files) foreach(var (t,p) in Ticks(f)){ w.WriteLine(new DateTime(t).ToString("yyyy-MM-dd HH:mm:ss.fff")+","+p.ToString(CultureInfo.InvariantCulture)); n++; }
    Console.WriteLine($"archivos={files.Count} ticks={n}");
  }
}
