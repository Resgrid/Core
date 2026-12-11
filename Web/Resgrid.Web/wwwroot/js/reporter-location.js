(() => {
  const code = document.getElementById('location-code');
  const capability = window.location.hash.slice(1) || history.state?.reporterLocationCapability || '';
  if (code && /^[1-9]\d{0,9}\.[\dA-F]{48}$/.test(capability)) {
    code.value = capability;
    code.type = 'hidden';
    document.getElementById('location-code-label').hidden = true;
    for (const choice of document.querySelectorAll('[data-location-language]')) {
      choice.href += '#' + capability;
    }
    history.replaceState({ ...history.state, reporterLocationCapability: capability }, '', location.pathname + location.search);
  }

  const position = document.getElementById('location-position');
  if (!position || !navigator.geolocation) return;
  const fix = document.getElementById('location-fix');
  const fields = position.form.elements;
  const formatter = new Intl.NumberFormat(document.documentElement.lang);
  position.hidden = false;
  let ageTimer;
  let updateAge;
  let active = true;
  const onClick = () => {
    clearInterval(ageTimer);
    updateAge = null;
    for (const field of ['Latitude', 'Longitude', 'Accuracy', 'Measured']) fields.namedItem(field).value = '';
    position.disabled = true;
    fix.textContent = '';
    navigator.geolocation.getCurrentPosition(({ coords, timestamp }) => {
      if (!active) return;
      fields.namedItem('Latitude').value = coords.latitude.toFixed(7);
      fields.namedItem('Longitude').value = coords.longitude.toFixed(7);
      fields.namedItem('Accuracy').value = coords.accuracy.toFixed(1);
      fields.namedItem('Measured').value = new Date(timestamp).toISOString();
      updateAge = () => {
        const age = formatter.format(Math.max(0, Math.round((Date.now() - timestamp) / 1000)));
        fix.textContent = `${coords.latitude.toFixed(5)}, ${coords.longitude.toFixed(5)} · ${fix.dataset.accuracy} ±${formatter.format(Math.round(coords.accuracy))} m · ${fix.dataset.age} ${age} s`;
      };
      updateAge();
      ageTimer = setInterval(updateAge, 1000);
      position.disabled = false;
    }, () => {
      if (!active) return;
      fix.textContent = fix.dataset.failure;
      position.disabled = false;
    }, { enableHighAccuracy: false, maximumAge: 0, timeout: 12000 });
  };
  position.addEventListener('click', onClick);
  window.addEventListener('pagehide', () => {
    active = false;
    clearInterval(ageTimer);
    position.removeEventListener('click', onClick);
  });
  window.addEventListener('pageshow', (event) => {
    if (!event.persisted) return;
    active = true;
    if (updateAge) {
      updateAge();
      ageTimer = setInterval(updateAge, 1000);
    }
    position.disabled = false;
    position.addEventListener('click', onClick);
  });
})();
