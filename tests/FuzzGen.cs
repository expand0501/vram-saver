// Random but valid DDS files for the random tests.
using System; using System.Collections.Generic; using System.IO; using System.Linq; using System.Text;
namespace VramSaver { static class Gen {
 public static byte[] Dds(string fmt,int w,int h,int mips,Random r){
  var m=new MemoryStream(); var b=new BinaryWriter(m); int block=0,bits=0; uint pf=4,cc=0,R=0,G=0,B=0,A=0; int dx=0;
  switch(fmt){ case "DXT1":case "ATI1": block=8; break; case "DXT3":case "DXT5":case "ATI2": block=16; break; case "BC7": block=16; dx=98; break; case "BC1x": block=8; dx=71; break; case "BC5x": block=16; dx=83; break; case "RGBAx": bits=32; dx=28; break; case "SRGBx": bits=32; dx=29; break; case "BGRX": bits=32; pf=0x40;R=0xff0000;G=0xff00;B=0xff; break; case "BGRA": bits=32; pf=0x41;R=0xff0000;G=0xff00;B=0xff;A=0xff000000; break; case "RGBA": bits=32; pf=0x41;R=0xff;G=0xff00;B=0xff0000;A=0xff000000; break; case "BGR": bits=24; pf=0x40;R=0xff0000;G=0xff00;B=0xff; break; case "L8": bits=8; pf=0x20000;R=0xff; break; case "565": bits=16; pf=0x40;R=0xf800;G=0x7e0;B=0x1f; break; case "16F": bits=64; cc=113; break; }
  if(dx>0) cc=0x30315844; else if(block>0) cc=BitConverter.ToUInt32(Encoding.ASCII.GetBytes(fmt),0);
  b.Write(0x20534444);b.Write(124);b.Write(0x1007|(mips>1?0x20000:0));b.Write(h);b.Write(w);b.Write(0);b.Write(0);b.Write(mips);for(int i=0;i<11;i++)b.Write(0);b.Write(32);b.Write(pf);b.Write(cc);b.Write(pf==4?0:bits);b.Write(R);b.Write(G);b.Write(B);b.Write(A);b.Write(mips>1?0x401008:0x1000);for(int i=0;i<4;i++)b.Write(0);
  if(dx>0){b.Write(dx);b.Write(3);b.Write(0);b.Write(1);b.Write(0);}
  double fx=r.NextDouble()*6,fy=r.NextDouble()*6; int noise=r.Next(0,12);
  for(int k=0;k<mips;k++){ int lw=Math.Max(1,w>>k),lh=Math.Max(1,h>>k);
   if(block>0){ var l=new byte[(lw+3)/4*((lh+3)/4)*block]; r.NextBytes(l); if(fmt=="BC7") for(int i=0;i<l.Length;i+=16) l[i]=0x40; m.Write(l,0,l.Length); }
   else { int px=bits/8; var l=new byte[lw*lh*px]; if(px==8) { for(int i=1;i<l.Length;i+=2) l[i]=0x38; } else for(int y=0;y<lh;y++)for(int x=0;x<lw;x++)for(int c=0;c<px;c++) l[(y*lw+x)*px+c]=(byte)Math.Max(0,Math.Min(255,128+90*Math.Sin(fx*x/lw+c)*Math.Cos(fy*y/lh)+r.Next(-noise,noise+1))); m.Write(l,0,l.Length); } }
  return m.ToArray(); }
 public static T Pick<T>(Random r,params T[] a){ return a[r.Next(a.Length)]; }
} }
