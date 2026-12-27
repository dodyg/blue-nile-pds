using Microsoft.EntityFrameworkCore;

namespace BlueNilePds.Pds.ActorStore.Db;

public class ActorStoreDb : DbContext
{
    private ActorStoreDb() : base(new DbContextOptionsBuilder<ActorStoreDb>()
        .UseSqlite("Data Source=stubactorstore.db").Options)
    {
    }

    public ActorStoreDb(DbContextOptions<ActorStoreDb> options) : base(options)
    {
    }

    public DbSet<AccountPref> AccountPrefs { get; set; }
    public DbSet<RepoRoot> RepoRoots { get; set; }
    public DbSet<Backlink> Backlinks { get; set; }
    public DbSet<Blob> Blobs { get; set; }
    public DbSet<RecordBlob> RecordBlobs { get; set; }
    public DbSet<Record> Records { get; set; }
    public DbSet<RepoBlock> RepoBlocks { get; set; }

    public DbSet<SpaceAuthority> SpaceAuthorities => Set<SpaceAuthority>();
    public DbSet<SpaceMember> SpaceMembers => Set<SpaceMember>();
    public DbSet<SpaceWriter> SpaceWriters => Set<SpaceWriter>();
    public DbSet<SpaceRegistration> SpaceRegistrations => Set<SpaceRegistration>();
    public DbSet<GroupJoinRequest> GroupJoinRequests => Set<GroupJoinRequest>();
    public DbSet<GroupModSubject> GroupModSubjects => Set<GroupModSubject>();
    public DbSet<GroupModEvent> GroupModEvents => Set<GroupModEvent>();
    public DbSet<SpaceSyncDelivery> SpaceSyncDeliveries => Set<SpaceSyncDelivery>();

    public DbSet<SpaceCredentialRevocation> SpaceCredentialRevocations => Set<SpaceCredentialRevocation>();
    public DbSet<SpaceRepo> SpaceRepos => Set<SpaceRepo>();
    public DbSet<SpaceRecord> SpaceRecords => Set<SpaceRecord>();
    public DbSet<SpaceRecordBlob> SpaceRecordBlobs => Set<SpaceRecordBlob>();
    public DbSet<SpaceRepoOp> SpaceRepoOps => Set<SpaceRepoOp>();
    public DbSet<SpaceWriterNotification> SpaceWriterNotifications => Set<SpaceWriterNotification>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<SpaceRepo>().HasKey(repo => repo.Space);
        modelBuilder.Entity<SpaceRecord>().HasKey(record => new { record.Space, record.Collection, record.Rkey });
        modelBuilder.Entity<SpaceRepoOp>().HasKey(op => new { op.Space, op.Rev, op.Index });
        modelBuilder.Entity<SpaceWriterNotification>().HasKey(row => new { row.Space, row.Rev });

        var spaceBlob = modelBuilder.Entity<SpaceRecordBlob>();
        spaceBlob.HasKey(blob => new { blob.Space, blob.Collection, blob.Rkey, blob.BlobCid });
        spaceBlob.HasIndex(blob => blob.BlobCid);
        spaceBlob.HasOne<SpaceRecord>().WithMany()
            .HasForeignKey(blob => new { blob.Space, blob.Collection, blob.Rkey })
            .OnDelete(DeleteBehavior.Cascade);

        // repo_root_pkey = {did}
        modelBuilder.Entity<RepoRoot>().HasKey(rr => rr.Did);

        // repo_block_pkey = {cid}
        modelBuilder.Entity<RepoBlock>().HasKey(rb => rb.Cid);

        // repo_block_repo_rev_idx = {repoRev, cid}
        modelBuilder.Entity<RepoBlock>().HasIndex(rb => new {rb.RepoRev, rb.Cid});

        // record_pkey = {uri}
        modelBuilder.Entity<Record>().HasKey(r => r.Uri);

        // record_cid_idx = {cid}
        modelBuilder.Entity<Record>().HasIndex(r => r.Cid);

        // record_collection_idx = {collection}
        modelBuilder.Entity<Record>().HasIndex(r => r.Collection);

        // record_repo_rev_idx = {repoRev}
        modelBuilder.Entity<Record>().HasIndex(r => r.RepoRev);

        // blob_pkey = {cid}
        modelBuilder.Entity<Blob>().HasKey(b => b.Cid);

        // blob_tempKey_idx = {tempKey}
        modelBuilder.Entity<Blob>().HasIndex(b => b.TempKey);

        // record_blob_pkey = {blobCid, recordUri}
        modelBuilder.Entity<RecordBlob>().HasKey(rb => new {rb.BlobCid, rb.RecordUri});

        // backlink_pkey = {uri, path}
        modelBuilder.Entity<Backlink>().HasKey(bl => new {bl.Uri, bl.Path});

        // backlink_link_to_idx = {path, linkTo}
        modelBuilder.Entity<Backlink>().HasIndex(bl => new {bl.Path, bl.LinkTo});

        // account_pref_pkey = {id}
        modelBuilder.Entity<AccountPref>().HasKey(ap => ap.Id);


         modelBuilder
        .Entity<Blob>()
        .Property(e => e.Status)
        .HasConversion(
            v => v.ToString(),
            v => (BlobStatus)Enum.Parse(typeof(BlobStatus), v));
    }
}