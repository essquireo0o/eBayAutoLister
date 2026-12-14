// Shows the "Blog" link only once there is something to read. 404 on the desktop build: stays hidden.
fetch('/api/blog/count')
  .then(r => (r.ok ? r.json() : null))
  .then(d => { if (d && d.total > 0) document.querySelectorAll('[data-blog-link]').forEach(a => { a.hidden = false; }); })
  .catch(() => {});
