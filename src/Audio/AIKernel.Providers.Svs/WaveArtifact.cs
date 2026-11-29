using System.Text;

namespace AIKernel.Providers.Svs;

internal sealed record WaveArtifact(int Rate, int Channels, long Frames)
{
    internal static WaveArtifact Inspect(Stream stream)
    {
        using var reader = new BinaryReader(stream, Encoding.ASCII, leaveOpen:true);
        string Tag() => Encoding.ASCII.GetString(reader.ReadBytes(4));
        static SvsException Invalid() => new("SVS_INVALID_AUDIO","Expected a complete PCM24 RIFF/WAVE master.");
        if (stream.Length < 44 || stream.Length > 512L*1024*1024 || Tag()!="RIFF" ||
            reader.ReadUInt32()!=stream.Length-8 || Tag()!="WAVE") throw Invalid();
        int channels=0, rate=0, align=0;
        long bytes=0;
        while (stream.Position<stream.Length)
        {
            if (stream.Length-stream.Position<8) throw Invalid();
            var tag=Tag();
            var size=reader.ReadUInt32();
            var next=stream.Position+size+(size%2);
            if (next>stream.Length) throw Invalid();
            switch (tag)
            {
                case "fmt ":
                    if (channels!=0 || size<16 || reader.ReadUInt16()!=1) throw Invalid();
                    channels=reader.ReadUInt16();
                    rate=reader.ReadInt32();
                    var byteRate=reader.ReadUInt32();
                    align=reader.ReadUInt16();
                    if (channels is <1 or >8 || rate is <8000 or >192000 || byteRate!=rate*align ||
                        align!=channels*3 || reader.ReadUInt16()!=24) throw Invalid();
                    break;
                case "data":
                    if (align==0 || size==0 || bytes!=0 || size%align!=0) throw Invalid();
                    bytes=size;
                    break;
            }
            stream.Position=next;
        }
        if (bytes==0) throw Invalid();
        stream.Position=0;
        return new(rate,channels,bytes/align);
    }
}
