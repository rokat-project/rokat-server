namespace Rokat.Domain.Bots;

/// <summary>Keeps an authorized interaction attachment alive and records safe metadata without a public download capability.</summary>
public sealed class BotResultAttachment
{
    private BotResultAttachment()
    {
    }

    public BotResultAttachment(Guid resultId, Guid fileId, string name, string contentType, long size, int position)
    {
        ResultId = resultId;
        FileId = fileId;
        Name = name;
        ContentType = contentType;
        Size = size;
        Position = position;
    }

    public Guid ResultId { get; private set; }
    public Guid FileId { get; private set; }
    public string Name { get; private set; } = "";
    public string ContentType { get; private set; } = "";
    public long Size { get; private set; }
    public int Position { get; private set; }
}
