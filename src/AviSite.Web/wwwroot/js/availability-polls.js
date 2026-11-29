(() => {
  const root = document.querySelector('[data-availability-poll][data-overlap-url]');
  if (!root) return;
  const status = document.getElementById('availability-update');
  const zoneSelect = root.querySelector('select[name="zone"]');
  const localZone = Intl.DateTimeFormat().resolvedOptions().timeZone;
  if (zoneSelect && localZone && !root.querySelector('input[name="editToken"]')?.value && [...zoneSelect.options].some(o => o.value === localZone))
    zoneSelect.value = localZone;

  // Convert structured YYYY-MM-DD HH:mm\u2013HH:mm labels from the poll zone.
  // The selected responder zone defaults to the browser's zone and remains editable.
  const formatParts = (date, zone) => Object.fromEntries(new Intl.DateTimeFormat('en-CA', {
    timeZone: zone, year: 'numeric', month: '2-digit', day: '2-digit',
    hour: '2-digit', minute: '2-digit', hourCycle: 'h23'
  }).formatToParts(date).filter(p => p.type !== 'literal').map(p => [p.type, Number(p.value)]));
  const zonedInstant = (dateText, timeText, zone) => {
    const [year, month, day] = dateText.split('-').map(Number);
    const [hour, minute] = timeText.split(':').map(Number);
    const desired = Date.UTC(year, month - 1, day, hour, minute);
    let guess = desired;
    // Iterative offset correction uses the IANA database via Intl, including DST.
    for (let i = 0; i < 4; i++) {
      const got = formatParts(new Date(guess), zone);
      const represented = Date.UTC(got.year, got.month - 1, got.day, got.hour, got.minute);
      const correction = desired - represented;
      if (!correction) break;
      guess += correction;
    }
    const check = formatParts(new Date(guess), zone);
    if (check.year !== year || check.month !== month || check.day !== day || check.hour !== hour || check.minute !== minute)
      return null; // Reject nonexistent local times at a DST transition.
    return new Date(guess);
  };
  const renderLocalTimes = () => {
    const sourceZone = root.dataset.pollTimeZone;
    const targetZone = zoneSelect?.value || localZone;
    if (!sourceZone || !targetZone) return;
    for (const el of root.querySelectorAll('th, legend')) {
      el.querySelectorAll('.poll-local-time').forEach(n => n.remove());
      const textNode = [...el.childNodes].find(n => n.nodeType === Node.TEXT_NODE && /^\s*\d{4}-\d{2}-\d{2}\s+\d{2}:\d{2}\s*[\u2013-]\s*\d{2}:\d{2}\s*$/.test(n.textContent));
      if (!textNode) continue;
      const m = textNode.textContent.trim().match(/^(\d{4}-\d{2}-\d{2})\s+(\d{2}:\d{2})\s*[\u2013-]\s*(\d{2}:\d{2})$/);
      if (!m) continue;
      const start = zonedInstant(m[1], m[2], sourceZone);
      const endDate = m[3] <= m[2] ? new Date(Date.parse(`${m[1]}T00:00:00Z`) + 86400000).toISOString().slice(0, 10) : m[1];
      const end = zonedInstant(endDate, m[3], sourceZone);
      if (!start || !end) continue;
      const fmt = new Intl.DateTimeFormat(undefined, { timeZone: targetZone, dateStyle: 'medium', timeStyle: 'short' });
      const local = document.createElement('small');
      local.className = 'poll-local-time';
      local.textContent = ` (your time: ${fmt.format(start)}\u2013${fmt.format(end)} ${targetZone})`;
      el.append(local);
    }
  };
  renderLocalTimes();
  zoneSelect?.addEventListener('change', renderLocalTimes);

  let previous = '';
  const refresh = async () => {
    try {
      const response = await fetch(root.dataset.overlapUrl, { cache: 'no-store', credentials: 'omit' });
      if (!response.ok) return;
      const data = await response.json();
      const rows = new Map(data.slots.map(slot => [slot.id, slot.counts]));
      const best = [...rows.values()].reduce((max, count) => Math.max(max, count.Available || 0), 0);
      const signature = JSON.stringify(data.slots);
      for (const item of root.querySelectorAll('[data-slot-id]')) {
        const counts = rows.get(item.dataset.slotId);
        if (!counts) continue;
        for (const cell of item.querySelectorAll('[data-count]')) {
          const key = cell.dataset.count;
          if (Object.hasOwn(counts, key)) cell.textContent = String(counts[key]);
        }
        if (item.matches('tr')) item.classList.toggle('best-overlap', best > 0 && (counts.Available || 0) === best);
      }
      if (signature !== previous && previous !== '' && status) status.textContent = 'Availability totals updated.';
      previous = signature;
    } catch { /* Keep server-rendered totals if live refresh is unavailable. */ }
    finally { window.setTimeout(refresh, 15000); }
  };
  window.setTimeout(refresh, 15000);
})();
