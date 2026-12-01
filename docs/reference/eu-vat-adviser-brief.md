# EU VAT — questions for the tax adviser (before entering the EU market)

> **Status:** parked by the owner on 2026-12-01. We'll focus on other markets for now. This note must be settled with the tax adviser **before** the first sale from our home EU Member State to consumers in other EU Member States. Our home Member State isn't chosen yet.
> **Tracking:** launch gate PRD Appendix B.10; tracker rows `eu_vat_rate_table_tedb_verification` and `tax_p1b_followups_reduced_rates`; design ADR-0063 § 16.

## Background: what the platform already does

- Shelf prices are **final and tax-inclusive** on EU storefronts. The customer always pays the listed price, and VAT is calculated out of it.
- **Under the €10,000 threshold** of intra-EU distance sales to consumers per calendar year, checkout applies our **home** Member State's rate.
- **Above the threshold**, checkout applies the **buyer's (destination) Member State's** rate. That VAT is declared through the Union **One-Stop-Shop (OSS)** return.
- Business buyers can give a tax ID at checkout.
- The destination rates come from a built-in rate table: one standard rate and its effective date per Member State, plus Northern Ireland.

**Why accuracy matters.** Prices are tax-inclusive, so a wrong rate doesn't change what the customer pays. It changes how much VAT we declare and pay to each country. An over-declared rate eats our margin. An under-declared rate is a compliance exposure that would surface in an audit.

## Item 1 — Verify the standard-rate table (launch gate)

The table's rates were entered from each Member State's national legislation. **Nobody has cross-checked them against the Commission's TEDB (Taxes in Europe Database).** Please confirm:

1. **Standard rates.** Confirm each EU-27 Member State's standard VAT rate and its effective date as at our EU go-live date. Also tell us the process we should follow to pick up later rate changes, each with its effective date.
2. **Northern Ireland (XI).** The table taxes it at the UK rate of 20% under the Windsor Framework / Northern Ireland Protocol rules for goods. Please confirm this, against HMRC guidance.
3. **Special territories outside the EU VAT area.** We recognise these by postcode. **Until you confirm them, we tax them as their Member State.**

   | Territory | Postcode(s) we use |
   |---|---|
   | Heligoland (DE) | 27498 |
   | Büsingen am Hochrhein (DE) | 78266 |
   | Livigno (IT) | 23041 (we have not confirmed whether Trepalle uses a different postcode) |
   | Campione d'Italia (IT) | 22061 |
   | Mount Athos (GR) | 63086 |

   Please confirm the postcodes, and that these territories are outside the VAT area under Art. 6 of the VAT Directive. In particular, confirm Campione d'Italia's treatment after Directive (EU) 2019/475, and the Art. 6 paragraph and letter we cite for each (Campione d'Italia is currently recorded as Art. 6(1)(f), to verify).
4. **Place of supply for manual services.** Owner decision of 2026-11-15: manual services sold with goods, such as installation, are **taxed where performed, i.e. at the ship-to address**. That includes work on immovable property (Art. 47) and B2B sales. Please confirm this is correct for our model before EU launch.

## Item 2 — Reduced rates

Today **every product is taxed at its country's standard rate.** Most Member States apply reduced rates to some goods, for example books, food, children's clothing and medical items. Germany, for instance, has 19% standard and 7% reduced.

We need from you:

1. **Product types.** Which of our product types qualify for a reduced, super-reduced or zero rate, in which Member States, at what rate and from what effective date. Our catalogue at EU launch will be provided separately.
2. **Product categories.** Any category definitions or classification codes, such as CN codes, that the rate depends on, so that we can tag products correctly.

**What we'll build once you answer:** a VAT category on each product. The checkout will pass it to the tax calculation, which will pick the matching rate from the table, standard or reduced.

## What we need back

- A confirmed rate table: country → category → rate → effective date.
- The confirmed special-territory list and postcodes.
- A yes or a correction on the manual-services rule.
- The reduced-rate mapping for our product types.

<details><summary>Engineering references (for the team, not the adviser)</summary>

- Rate table: `EuVatRateTable.Current` in `src/Services/Ordering/Domain/EuVat.cs`, pinned by `EuOssTaxStrategyTests.StandardRates2026`. Update both together.
- Special territories: `EuVatTerritories` (`src/Services/Ordering/Domain/EuVatTerritories.cs`). Flip `PostcodesVerified` once the adviser confirms.
- Reduced rates path: a Catalog product VAT category projected to Ordering as `TaxLineInput.TaxCategoryCode`.
- Research and Art. 6 letters: `docs/reference/tax-invoicing-research.md` § 2.0. Design: ADR-0063 § 16.
</details>
