namespace RiotPrefill.ReleaseManifestFile
{
    /// <summary>
    /// TODO
    /// This was taken verbatim from LeagueToolkit (https://github.com/LeagueToolkit/LeagueToolkit).
    /// The reason for copying this is to dramatically improve the performance of manifest parsing, from nearly 2 seconds down to ~300ms.
    ///
    /// I would like to use the more recent beta versions of LeagueToolkit to see if the performance is fixed in it, however
    /// it errors out with some sort of NotImplementedException.  I should maybe look into this in the future and see what the deal is.
    /// </summary>
    public sealed class ReleaseManifest
    {
        public ulong ID { get; private set; }
        public IList<ReleaseManifestBundle> Bundles => this._body.Bundles;
        public IList<ReleaseManifestLanguage> Languages => this._body.Languages;
        public IList<LeagueToolkit.IO.ReleaseManifestFile.ReleaseManifestFile> Files => this._body.Files;

        private readonly ReleaseManifestBody _body;

        public ReleaseManifest(string fileLocation) : this(File.OpenRead(fileLocation))
        {

        }

        //TODO improve performance
        public ReleaseManifest(byte[] manifestBytes) : this(new MemoryStream(manifestBytes))
        {

        }

        public ReleaseManifest(Stream stream)
        {
            using BinaryReader br = new(stream);

            string magic = Encoding.ASCII.GetString(br.ReadBytes(4));
            if (magic != "RMAN")
                throw new InvalidFileSignatureException();

            byte major = br.ReadByte();
            byte minor = br.ReadByte();
            // NOTE: only check major because minor version are compatabile forwards-backwards
            if (major != 2)
                throw new Exception("Invalid version");

            //Could possibly be Compression Type
            byte unknown = br.ReadByte();
            if (unknown != 0)
                throw new Exception("Unknown: " + unknown);

            byte signatureType = br.ReadByte();
            uint contentOffset = br.ReadUInt32();
            uint compressedContentSize = br.ReadUInt32();
            this.ID = br.ReadUInt64();
            uint decompressedContentSize = br.ReadUInt32();

            br.BaseStream.Seek(contentOffset, SeekOrigin.Begin);
            using MemoryOwner<byte> compressedData = MemoryOwner<byte>.Allocate((int)compressedContentSize);
            var _ = br.Read(compressedData.Span);

            if (signatureType != 0)
            {
                byte[] signature = br.ReadBytes(256);
                // NOTE: verify signature here
            }

            using var decompressor = new ZstdSharp.Decompressor();
            using MemoryOwner<byte> decompressedData = MemoryOwner<byte>.Allocate((int)decompressedContentSize);
            decompressor.Unwrap(compressedData.Span, decompressedData.Span);

            this._body = ReleaseManifestBody.Serializer.Parse(decompressedData.Memory);
        }
    }
}