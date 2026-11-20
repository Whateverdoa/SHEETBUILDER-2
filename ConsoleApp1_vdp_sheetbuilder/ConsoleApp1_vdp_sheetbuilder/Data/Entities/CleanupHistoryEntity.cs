using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace ConsoleApp1_vdp_sheetbuilder.Data.Entities;

[Table("CleanupHistory")]
public class CleanupHistoryEntity
{
    [Key]
    public int Id { get; set; }

    public DateTime CleanupTime { get; set; }
    public int FilesDeleted { get; set; }
    public long BytesFreed { get; set; }
    public int FilesScanned { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
