using Microsoft.Data.Sqlite;

namespace AviSite.Web.Store;

public sealed record PollSlot(string Id, string Label, string Kind="time");
public sealed record PollResponse(int Id, string Name, string TimeZone, IReadOnlyDictionary<string,string> Answers, string? Email=null, string? EditToken=null);
public sealed record AvailabilityPoll(string Id, string Token, string OrganizationId, string TeamId, string CreatorEmail, string Title, string Details, string TimeZone, bool Closed, bool HideNames, bool RestrictResponses, string? Decision, IReadOnlyList<PollSlot> Slots, IReadOnlyList<PollResponse> Responses, bool ReviewRequired, string Mode="slots", string? PasscodeHash=null);

/// <summary>Persistent organization-scoped availability polls.</summary>
public sealed class AvailabilityPollStore(SiteDb db, TimeProvider clock)
{
    public AvailabilityPollStore EnsureSchema() => this;

    public AvailabilityPoll Create(string org, string team, string actor, string title, string details, string zone, IEnumerable<PollSlot> slots, string mode="slots", string? passcode=null)
    {
        var id=Guid.NewGuid().ToString("N"); var token=Guid.NewGuid().ToString("N");
        using var c=db.Open();
        SiteDb.Exec(c,"INSERT INTO availability_polls(id,token,organization_id,team_id,creator_email,title,details,timezone,created_utc,updated_utc,mode,restrict_responses,access_passcode_hash) VALUES($id,$token,$org,$team,$actor,$title,$details,$zone,$now,$now,$mode,$restrict,$hash)",null,("$id",id),("$token",token),("$org",org),("$team",team),("$actor",actor),("$title",title.Trim()),("$details",details.Trim()),("$zone",zone),("$now",SiteDb.Iso(clock.GetUtcNow())),("$mode",mode),("$restrict",string.IsNullOrWhiteSpace(passcode)?0:1),("$hash",string.IsNullOrWhiteSpace(passcode)?null:AviSite.Web.Security.AdminPassword.Hash(passcode)));
        SaveSlots(c,id,slots);
        return GetByToken(token)!;
    }
    public AvailabilityPoll? GetByToken(string token) { using var c=db.Open(); using var q=SiteDb.Cmd(c,"SELECT id FROM availability_polls WHERE token=$t",null,("$t",token)); var id=q.ExecuteScalar() as string; return id is null?null:Load(c,id); }
    public AvailabilityPoll? GetOwned(string id,string org,string team) { using var c=db.Open(); using var q=SiteDb.Cmd(c,"SELECT id FROM availability_polls WHERE id=$id AND organization_id=$org AND team_id=$team",null,("$id",id),("$org",org),("$team",team)); return q.ExecuteScalar() is string found?Load(c,found):null; }
    public (bool Ok,string? EditToken) Respond(string token,string name,string zone,IReadOnlyDictionary<string,string> answers,string? editToken=null,string? email=null,string? passcode=null)
    {
        var p=GetByToken(token); if(p is null||p.Closed||string.IsNullOrWhiteSpace(name)||name.Trim().Length>120||name.Any(char.IsControl)||!TimeZoneInfo.GetSystemTimeZones().Any(x=>x.Id==zone)||(!string.IsNullOrWhiteSpace(email)&&AccountRules.CheckEmail(email)is not null)) return (false,null);
        if(p.RestrictResponses && !AviSite.Web.Security.AdminPassword.Verify(passcode??"",p.PasscodeHash))return(false,null);
        if(answers.Count!=p.Slots.Count||answers.Any(x=>!p.Slots.Any(s=>s.Id==x.Key)||x.Value is not ("Available" or "Maybe" or "Unavailable" or "CanMakeItWork")))return (false,null);
        using var c=db.Open();
        if(editToken is not null)
        {
            using var check=SiteDb.Cmd(c,"SELECT id FROM availability_responses WHERE poll_id=$p AND edit_token=$t",null,("$p",p.Id),("$t",editToken));if(check.ExecuteScalar() is not long rid)return(false,null);if(!string.IsNullOrWhiteSpace(email)){using var duplicate=SiteDb.Cmd(c,"SELECT 1 FROM availability_responses WHERE poll_id=$p AND email=$email AND id<>$id",null,("$p",p.Id),("$email",AccountRules.Normalize(email)),("$id",rid));if(duplicate.ExecuteScalar() is not null)return(false,null);}
            SiteDb.Exec(c,"UPDATE availability_responses SET name=$name,timezone=$zone,answers=$answers,updated_utc=$now,email=$email WHERE id=$id",null,("$name",name.Trim()),("$zone",zone),("$answers",System.Text.Json.JsonSerializer.Serialize(answers)),("$now",SiteDb.Iso(clock.GetUtcNow())),("$email",string.IsNullOrWhiteSpace(email)?null:AccountRules.Normalize(email)),("$id",rid));return(true,editToken);
        }
        if(!string.IsNullOrWhiteSpace(email)){using var duplicate=SiteDb.Cmd(c,"SELECT 1 FROM availability_responses WHERE poll_id=$p AND email=$email",null,("$p",p.Id),("$email",AccountRules.Normalize(email)));if(duplicate.ExecuteScalar() is not null)return(false,null);}
        var secret=Guid.NewGuid().ToString("N")+Guid.NewGuid().ToString("N");
        SiteDb.Exec(c,"INSERT INTO availability_responses(poll_id,name,timezone,answers,updated_utc,email,edit_token) VALUES($id,$name,$zone,$answers,$now,$email,$edit)",null,("$id",p.Id),("$name",name.Trim()),("$zone",zone),("$answers",System.Text.Json.JsonSerializer.Serialize(answers)),("$now",SiteDb.Iso(clock.GetUtcNow())),("$email",string.IsNullOrWhiteSpace(email)?null:AccountRules.Normalize(email)),("$edit",secret));return(true,secret);
    }
    public bool Edit(string id,string org,string team,string title,string details,string zone,IEnumerable<PollSlot> slots)
    {
        var old=GetOwned(id,org,team); if(old is null||old.Closed)return false;
        var next=slots.ToArray(); if(title.Trim().Length is <1 or >120||title.Any(char.IsControl)||details.Length>1000||!TimeZoneInfo.GetSystemTimeZones().Any(z=>z.Id==zone)||next.Length is <1 or >100||next.Any(s=>!System.Text.RegularExpressions.Regex.IsMatch(s.Id??"",@"\A[a-zA-Z0-9_-]{1,64}\z")||string.IsNullOrWhiteSpace(s.Label)||s.Label.Trim().Length>240||s.Label.Any(char.IsControl)||s.Kind is not ("time" or "day"))||next.Select(s=>s.Id).Distinct().Count()!=next.Length)return false;
        using var c=db.Open(); using var tx=c.BeginTransaction();
        var changed=old.Slots.Count!=next.Length||old.Slots.Any(s=>!next.Any(n=>n.Id==s.Id&&n.Label==s.Label&&n.Kind==s.Kind));
        SiteDb.Exec(c,"UPDATE availability_polls SET title=$t,details=$d,timezone=$z,updated_utc=$now,review_required=CASE WHEN $changed THEN 1 ELSE review_required END WHERE id=$id",tx,("$t",title.Trim()),("$d",details.Trim()),("$z",zone),("$now",SiteDb.Iso(clock.GetUtcNow())),("$id",id),("$changed",changed?1:0));
        var preserved=old.Slots.Where(s=>next.Any(n=>n.Id==s.Id&&n.Label==s.Label&&n.Kind==s.Kind)).Select(s=>s.Id).ToHashSet();
        foreach(var r in old.Responses){var filtered=r.Answers.Where(a=>preserved.Contains(a.Key)).ToDictionary(); SiteDb.Exec(c,"UPDATE availability_responses SET answers=$a WHERE id=$id",tx,("$a",System.Text.Json.JsonSerializer.Serialize(filtered)),("$id",r.Id));}
        SiteDb.Exec(c,"DELETE FROM availability_slots WHERE poll_id=$id",tx,("$id",id));
        foreach(var s in next)SiteDb.Exec(c,"INSERT INTO availability_slots(poll_id,id,label,kind) VALUES($p,$i,$l,$k)",tx,("$p",id),("$i",s.Id),("$l",s.Label),("$k",s.Kind)); tx.Commit();return true;
    }
    public IReadOnlyList<AvailabilityPoll> ListManaged(string org,string team){using var c=db.Open();using var q=SiteDb.Cmd(c,"SELECT id FROM availability_polls WHERE organization_id=$o AND team_id=$t ORDER BY created_utc DESC",null,("$o",org),("$t",team));var ids=new List<string>();using(var r=q.ExecuteReader())while(r.Read())ids.Add(r.GetString(0));return ids.Select(id=>Load(c,id)).ToArray();}
    public bool SetState(string id,string org,string team,bool? closed,string? decision,bool hideNames,bool restrict,bool? reviewRequired=null)
    { var poll=GetOwned(id,org,team); if(poll is null || (decision is not null && (!poll.Closed && closed!=true || !poll.Slots.Any(s=>s.Id==decision))))return false; using var c=db.Open(); SiteDb.Exec(c,"UPDATE availability_polls SET closed=COALESCE($c,closed),decision=$d,hide_names=$h,restrict_responses=$r,review_required=COALESCE($review,review_required),updated_utc=$now WHERE id=$id AND organization_id=$o AND team_id=$t",null,("$c",closed is null?null:closed.Value?1:0),("$d",decision),("$h",hideNames?1:0),("$r",restrict?1:0),("$review",reviewRequired is null?null:reviewRequired.Value?1:0),("$now",SiteDb.Iso(clock.GetUtcNow())),("$id",id),("$o",org),("$t",team));return true; }
    private static void SaveSlots(SqliteConnection c,string id,IEnumerable<PollSlot> slots){var a=slots.ToArray();if(a.Length is <1 or >100||a.Select(s=>s.Id).Distinct().Count()!=a.Length||a.Any(s=>!System.Text.RegularExpressions.Regex.IsMatch(s.Id??"",@"\A[a-zA-Z0-9_-]{1,64}\z")||string.IsNullOrWhiteSpace(s.Label)||s.Label.Trim().Length>240||s.Label.Any(char.IsControl)||s.Kind is not ("time" or "day")))throw new ArgumentException("Invalid poll slots");foreach(var s in a)SiteDb.Exec(c,"INSERT INTO availability_slots(poll_id,id,label,kind) VALUES($p,$i,$l,$k)",null,("$p",id),("$i",s.Id),("$l",s.Label.Trim()),("$k",s.Kind));}
    private static AvailabilityPoll Load(SqliteConnection c,string id)
    {
        using var q=SiteDb.Cmd(c,"SELECT token,organization_id,team_id,creator_email,title,details,timezone,closed,hide_names,restrict_responses,decision,review_required,mode,access_passcode_hash FROM availability_polls WHERE id=$id",null,("$id",id));using var r=q.ExecuteReader();if(!r.Read())throw new InvalidOperationException();var token=r.GetString(0);var org=r.GetString(1);var team=r.GetString(2);var creator=r.GetString(3);var title=r.GetString(4);var details=r.GetString(5);var zone=r.GetString(6);var closed=r.GetInt32(7)!=0;var hide=r.GetInt32(8)!=0;var restrict=r.GetInt32(9)!=0;var decision=r.IsDBNull(10)?null:r.GetString(10);var review=r.GetInt32(11)!=0;var mode=r.GetString(12);var passcodeHash=SiteDb.StrOrNull(r,13);r.Close();
        var slots=new List<PollSlot>();using(var s=SiteDb.Cmd(c,"SELECT id,label,kind FROM availability_slots WHERE poll_id=$p ORDER BY rowid",null,("$p",id)).ExecuteReader())while(s.Read())slots.Add(new(s.GetString(0),s.GetString(1),s.GetString(2)));
        var responses=new List<PollResponse>();using(var s=SiteDb.Cmd(c,"SELECT id,name,timezone,answers,email,edit_token FROM availability_responses WHERE poll_id=$p ORDER BY id",null,("$p",id)).ExecuteReader())while(s.Read())responses.Add(new(s.GetInt32(0),s.GetString(1),s.GetString(2),System.Text.Json.JsonSerializer.Deserialize<Dictionary<string,string>>(s.GetString(3))??[],SiteDb.StrOrNull(s,4),SiteDb.StrOrNull(s,5)));return new(id,token,org,team,creator,title,details,zone,closed,hide,restrict,decision,slots,responses,review,mode,passcodeHash);
    }
}
