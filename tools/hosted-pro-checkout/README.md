# Hosted ING Listing Pro checkout

This folder contains the hosted Pro purchase page and shared checkout client.
Caddy serves only the three exact paths /pro, /pro.js, and /pro-checkout.css
from the checkout release directory. The listing engine continues to serve
the account, CSRF, pricing, checkout, and PayPal confirmation APIs.

The public pricing page links Get Pro to https://app.inglisting.com/pro.
The shared client also adds a payment action to the existing License screen.
A customer signs in before checkout and explicitly chooses to continue to
PayPal. No application credential is included in these files.
