# RFI Rules (Never Invent Missing Structural Data)

When **any** approved project input is missing one or more required engineering properties:
- **Concrete grade / steel grade**
- **Rebar / longitudinal bars / main & distribution bars**
- **Stirrups / ties / confinement zones**
- **Clear cover**
- **Anchorage / development length / lap length**
- **Connection plates / bolts / welds / stiffeners**

**Mandatory action:**
1. Emit a **Revision Cloud / RFI** record naming the exact member `mark`, missing field(s), source sheet/section line, and plain-English problem text.
2. **Stop detailing/reinforcing that member** (never fabricate or guess rebar, grade, cover, or anchorage!).
3. **Continue safe work** on all validated members whose approved inputs are complete.
